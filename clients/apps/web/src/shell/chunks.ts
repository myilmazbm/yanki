import { useSyncExternalStore } from 'react';

/**
 * A lazy part of the app that cannot be loaded. Two causes look the same in the browser: the
 * network is cut (the part is still there; it loads when the connection is back) or the app was
 * updated while this page was open (P17 (f): the old parts are gone; only a reload helps). The
 * shell says "a new version may have been published" and offers the reload only when it has
 * evidence of the second: the server's page names another entry script, or the failed part
 * answers 404. A cut network never shows it.
 */
export type ChunkVerdict = 'version' | 'network';

const CHUNK_ERROR =
  /Failed to fetch dynamically imported module|error loading dynamically imported module|Importing a module script failed|Unable to preload CSS/i;

export function isChunkLoadError(error: unknown): boolean {
  return error instanceof Error && CHUNK_ERROR.test(error.message);
}

/** How long a probe of the server may take before it counts as "no network". */
const PROBE_TIMEOUT_MS = 5_000;

/** What judging needs from the browser (a seam for tests). */
export interface ChunkProbe {
  /** The browser's network signal. */
  readonly online: () => boolean;
  /** The entry script this page runs (`undefined` when it has none to compare, as in development). */
  readonly currentEntry: () => string | undefined;
  /** The entry script the server's page names now; throws when the server cannot be reached. */
  readonly serverEntry: () => Promise<string | undefined>;
  /** Whether the part at `url` is gone (404 or 410); throws when the server cannot be reached. */
  readonly partGone: (url: string) => Promise<boolean>;
}

function entryOf(document: Document): string | undefined {
  return document.querySelector('script[type="module"][src]')?.getAttribute('src') ?? undefined;
}

const browserProbe: ChunkProbe = {
  online: () => navigator.onLine,
  currentEntry: () => entryOf(document),
  serverEntry: async () => {
    const response = await fetch(new URL('/', window.location.origin), {
      cache: 'no-store',
      credentials: 'same-origin',
      signal: AbortSignal.timeout(PROBE_TIMEOUT_MS),
    });
    // A server error says nothing about the version.
    if (!response.ok) return undefined;
    return entryOf(new DOMParser().parseFromString(await response.text(), 'text/html'));
  },
  partGone: async (url) => {
    const response = await fetch(url, {
      method: 'HEAD',
      cache: 'no-store',
      credentials: 'same-origin',
      signal: AbortSignal.timeout(PROBE_TIMEOUT_MS),
    });
    return response.status === 404 || response.status === 410;
  },
};

let probe = browserProbe;

/** Replaces the browser probe (tests); returns a function that restores it. */
export function setChunkProbe(next: ChunkProbe): () => void {
  probe = next;
  versionChanged = false;
  return () => {
    probe = browserProbe;
    versionChanged = false;
  };
}

/** The address of the part a browser's import error names, when it is one of this origin's. */
function failedPartUrl(error: unknown): string | undefined {
  if (!(error instanceof Error)) return undefined;
  const found = /https?:\/\/[^\s'"]+/.exec(error.message)?.at(0);
  if (found === undefined) return undefined;
  try {
    const url = new URL(found);
    return url.origin === window.location.origin ? url.href : undefined;
  } catch {
    return undefined;
  }
}

async function judge(error: unknown): Promise<ChunkVerdict> {
  if (versionChanged) return 'version';
  if (!probe.online()) return 'network';
  try {
    const current = probe.currentEntry();
    if (current !== undefined) {
      const served = await probe.serverEntry();
      if (served !== undefined && served !== current) return 'version';
    }
    const url = failedPartUrl(error);
    if (url !== undefined && (await probe.partGone(url))) return 'version';
  } catch {
    // The server did not answer: the network.
    return 'network';
  }
  // The part is there and the page is current: a passing failure; it is tried again.
  return 'network';
}

/** One judgement per error object (a failure reaches the shell's event and a boundary). */
const judged = new WeakMap<object, Promise<ChunkVerdict>>();

/**
 * Why a lazy part failed to load (`error` is the import's error, {@link isChunkLoadError}). A
 * "version" verdict is remembered for the page: {@link useVersionChanged} turns true.
 */
export function judgeChunkFailure(error: unknown): Promise<ChunkVerdict> {
  const key = typeof error === 'object' && error !== null ? error : undefined;
  const known = key === undefined ? undefined : judged.get(key);
  if (known !== undefined) return known;
  const verdict = judge(error).then((result) => {
    if (result === 'version') markVersionChanged();
    return result;
  });
  if (key !== undefined) judged.set(key, verdict);
  return verdict;
}

let versionChanged = false;
const listeners = new Set<() => void>();

function markVersionChanged(): void {
  if (versionChanged) return;
  versionChanged = true;
  for (const listener of listeners) listener();
}

/** A failed part proved that a new version of the app was published (for the page's life). */
export function isVersionChanged(): boolean {
  return versionChanged;
}

export function useVersionChanged(): boolean {
  return useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    () => versionChanged,
  );
}

/**
 * Vite's preload failure event (every failed lazy import of the build fires it): each one is
 * judged, so a proven new version shows the shell's reload offer even where no boundary looks.
 */
export function watchChunkFailures(target: Window): void {
  target.addEventListener('vite:preloadError', (event) => {
    const payload = (event as Event & { payload?: unknown }).payload;
    if (isChunkLoadError(payload)) void judgeChunkFailure(payload);
  });
}
