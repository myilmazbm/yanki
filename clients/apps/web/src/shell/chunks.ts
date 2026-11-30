import { useSyncExternalStore } from 'react';

/**
 * A lazy chunk that cannot be loaded usually means the app was updated while this page was open:
 * the old chunk names are gone. The fix is a reload, which the shell offers.
 */
let failed = false;
const listeners = new Set<() => void>();

export function reportChunkFailure(): void {
  if (failed) return;
  failed = true;
  for (const listener of listeners) listener();
}

export function useChunkFailure(): boolean {
  return useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    () => failed,
  );
}

/** Vite's preload failure event and the browsers' dynamic import errors. */
export function watchChunkFailures(target: Window): void {
  target.addEventListener('vite:preloadError', reportChunkFailure);
}

const CHUNK_ERROR =
  /Failed to fetch dynamically imported module|error loading dynamically imported module|Importing a module script failed|Unable to preload CSS/i;

export function isChunkLoadError(error: unknown): boolean {
  return error instanceof Error && CHUNK_ERROR.test(error.message);
}
