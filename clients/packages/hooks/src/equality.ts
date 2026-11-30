/** `true` when both arrays hold the same elements (`Object.is`) in the same order. */
export function sameItems<T>(a: readonly T[], b: readonly T[]): boolean {
  if (a === b) return true;
  if (a.length !== b.length) return false;
  for (let index = 0; index < a.length; index++) {
    if (!Object.is(a[index], b[index])) return false;
  }
  return true;
}

/** A shared empty list, so "nothing" keeps one identity across renders. */
export const EMPTY: readonly never[] = Object.freeze([]);

/**
 * Ids as the core keeps them: lower case. Ids are ASCII UUIDs (a route parameter may carry
 * upper case), so the locale-blind casing is the right one here.
 */
export function normalizeId(id: string): string {
  // eslint-disable-next-line no-restricted-syntax -- ASCII UUID, not text a user reads
  return id.toLowerCase();
}
