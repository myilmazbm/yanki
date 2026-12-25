// A person's name for a notification: from the directory's cache, or asked and waited for within a
// bound (the ring's names, the starter of a meeting).
import type { DirectoryCache } from '@yanki/hooks';
import type { DirectoryLookup } from '../../../data/index.ts';

/** A notification's name is waited for this long at most. */
export const NAME_WAIT_MS = 1_000;

const nameOf = (lookup: DirectoryLookup): string | undefined =>
  lookup === null ? undefined : lookup?.displayName;

/** The name, or `undefined` when the directory has none or did not answer in time. */
export function nameWithin(directory: DirectoryCache, userId: string): Promise<string | undefined> {
  const cached = nameOf(directory.get(userId));
  if (cached !== undefined || directory.get(userId) === null) return Promise.resolve(cached);
  return new Promise((resolve) => {
    let off = (): void => undefined;
    const finish = (): void => {
      off();
      clearTimeout(timer);
      resolve(nameOf(directory.get(userId)));
    };
    const timer = setTimeout(finish, NAME_WAIT_MS);
    off = directory.subscribe(userId, finish);
    directory.request([userId]);
  });
}
