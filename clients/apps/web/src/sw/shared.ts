// What the service worker and the page agree on, beside the stored choice (`prefs.ts`).

/** The worker's file, at the origin's root so that its scope is the whole application. */
export const WORKER_URL = '/sw.js';
export const WORKER_SCOPE = '/';

/**
 * The message a clicked notification sends to an open tab of the application: open this
 * conversation there (`{ type, conversationId }`).
 */
export const OPEN_MESSAGE = 'yanki.push.open';

/** A canonical UUID, the form every id of the protocol has (lower case on the wire). */
const UUID = /^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/;

/** The id in its canonical lower-case form, or `undefined` when `value` is not one. */
export function idOf(value: unknown): string | undefined {
  if (typeof value !== 'string') return undefined;
  // eslint-disable-next-line no-restricted-syntax -- an id is ASCII hex, not text a person reads
  const lower = value.toLowerCase();
  return UUID.test(lower) ? lower : undefined;
}
