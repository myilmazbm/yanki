// What the page leaves for the service worker (docs/m5-plan.md T15 d): the person's choice of what a
// notification may show and the language to word it in, nothing else. Shared by the page's push
// module (it writes and removes) and the worker (it reads). Kept in IndexedDB, the one store both
// can reach; its own database (not the chat store's `yanki-chat-` prefix), removed whole at
// sign-out.
//
// No token, no name, no id of the person: the worker's request to the server carries the browser's
// session cookie, and without the record the worker shows only the general sentence.

/** What a notification may show: the settings' choice (`notifyPrefs.ts`, the same three values). */
export type WorkerContent = 'full' | 'sender' | 'hidden';
export type WorkerLocale = 'tr' | 'en';

export interface WorkerPrefs {
  readonly content: WorkerContent;
  readonly locale: WorkerLocale;
  /**
   * How long a ring lasts at most (the server's `Welcome.limits.ringSeconds`): an incoming call's
   * notification is closed after it.
   */
  readonly ringSeconds: number;
}

/** The database's name (exported for the tests and the sign-out's removal). */
export const PUSH_DATABASE = 'yanki-push';
const STORE = 'prefs';
const KEY = 'current';
const CONTENTS: readonly string[] = ['full', 'sender', 'hidden'] satisfies WorkerContent[];

/** Opens the database; `create` false: resolves `null` when it does not exist (and creates nothing). */
function open(factory: IDBFactory, create: boolean): Promise<IDBDatabase | null> {
  return new Promise((resolve, reject) => {
    let request: IDBOpenDBRequest;
    try {
      request = factory.open(PUSH_DATABASE, 1);
    } catch (error) {
      reject(error instanceof Error ? error : new Error('indexedDB.open failed'));
      return;
    }
    let absent = false;
    request.onupgradeneeded = () => {
      if (!create) {
        // It did not exist: a read leaves the browser as it was (the abort removes the new one).
        absent = true;
        request.transaction?.abort();
        return;
      }
      request.result.createObjectStore(STORE);
    };
    request.onsuccess = () => {
      resolve(request.result);
    };
    request.onerror = () => {
      if (absent) resolve(null);
      else reject(request.error ?? new Error('indexedDB.open failed'));
    };
    request.onblocked = () => {
      reject(new Error('indexedDB.open blocked'));
    };
  });
}

function done(transaction: IDBTransaction): Promise<void> {
  return new Promise((resolve, reject) => {
    transaction.oncomplete = () => {
      resolve();
    };
    transaction.onerror = () => {
      reject(transaction.error ?? new Error('transaction failed'));
    };
    transaction.onabort = () => {
      reject(transaction.error ?? new Error('transaction aborted'));
    };
  });
}

/** A stored value as the worker may use it, or `null` (absent or damaged: the general sentence). */
export function parseWorkerPrefs(value: unknown): WorkerPrefs | null {
  if (typeof value !== 'object' || value === null) return null;
  const record = value as Record<string, unknown>;
  const { content, locale, ringSeconds } = record;
  if (typeof content !== 'string' || !CONTENTS.includes(content)) return null;
  if (locale !== 'tr' && locale !== 'en') return null;
  return {
    content: content as WorkerContent,
    locale,
    ringSeconds:
      typeof ringSeconds === 'number' && Number.isFinite(ringSeconds) && ringSeconds > 0
        ? Math.min(ringSeconds, 300)
        : 60,
  };
}

/** The worker's read; `null` when nothing is stored, the store is damaged or unreachable. */
export async function readWorkerPrefs(factory: IDBFactory): Promise<WorkerPrefs | null> {
  let db: IDBDatabase | null;
  try {
    db = await open(factory, false);
  } catch {
    return null;
  }
  if (db === null) return null;
  try {
    if (!db.objectStoreNames.contains(STORE)) return null;
    const request = db.transaction(STORE, 'readonly').objectStore(STORE).get(KEY);
    const value = await new Promise<unknown>((resolve, reject) => {
      request.onsuccess = () => {
        resolve(request.result);
      };
      request.onerror = () => {
        reject(request.error ?? new Error('read failed'));
      };
    });
    return parseWorkerPrefs(value);
  } catch {
    return null;
  } finally {
    db.close();
  }
}

/** The page's write (at sign-in once subscribed, and on every change of the choice or language). */
export async function writeWorkerPrefs(factory: IDBFactory, prefs: WorkerPrefs): Promise<void> {
  const db = await open(factory, true);
  if (db === null) throw new Error('indexedDB.open returned nothing');
  try {
    const transaction = db.transaction(STORE, 'readwrite');
    transaction
      .objectStore(STORE)
      .put({ content: prefs.content, locale: prefs.locale, ringSeconds: prefs.ringSeconds }, KEY);
    await done(transaction);
  } finally {
    db.close();
  }
}

/** Whether a record exists (a change of the choice is written only then). */
export async function hasWorkerPrefs(factory: IDBFactory): Promise<boolean> {
  return (await readWorkerPrefs(factory)) !== null;
}

/** Removes the whole database (sign-out, the end of the session, notifications turned off). */
export function clearWorkerPrefs(factory: IDBFactory): Promise<void> {
  return new Promise((resolve, reject) => {
    let request: IDBOpenDBRequest;
    try {
      request = factory.deleteDatabase(PUSH_DATABASE);
    } catch (error) {
      reject(error instanceof Error ? error : new Error('indexedDB.deleteDatabase failed'));
      return;
    }
    request.onsuccess = () => {
      resolve();
    };
    request.onerror = () => {
      reject(request.error ?? new Error('indexedDB.deleteDatabase failed'));
    };
    // Blocked: a connection is still open (a worker reading this instant); the deletion completes
    // when it closes, and `success` follows then.
  });
}
