// What the service worker and the page agree on, beside the stored choice (`prefs.ts`).

/** The worker's file, at the origin's root so that its scope is the whole application. */
export const WORKER_URL = '/sw.js';
export const WORKER_SCOPE = '/';

/**
 * The message a clicked notification sends to an open tab of the application: open this
 * conversation there (`{ type, conversationId }`).
 */
export const OPEN_MESSAGE = 'yanki.push.open';

/**
 * The options of a message's notification, the page's and the worker's alike: a later message of
 * the conversation replaces the earlier notification (`tag`) and alerts again (`renotify`; without
 * it a browser replaces in silence). TypeScript's DOM types do not list `renotify`.
 *
 * `open`: the registration's open notifications with this tag. With web push on, one message can
 * reach both sides (the push while the page had no connection, then the page as it catches up):
 * when an open notification already announced this message, its replacement stays silent.
 */
export function messageOptions(
  conversationId: string,
  messageId: string,
  body: string,
  open: readonly { readonly data?: unknown }[] = [],
): NotificationOptions & { readonly renotify?: true } {
  const announced = open.some(
    (shown) => (shown.data as { messageId?: unknown } | null | undefined)?.messageId === messageId,
  );
  return {
    body,
    tag: conversationId,
    ...(announced ? {} : { renotify: true }),
    data: { kind: 'message', conversationId, messageId },
  };
}

/**
 * Closes the incoming-call notifications a page showed through the worker's registration
 * (docs/m5-plan.md P38 c) that nothing else will close: such a notification outlives its tab, and
 * no push comes to close it for a person who was connected. Closed: one whose `ringEndsAt` (the
 * longest the ring could last) is past `now` (the worker, at every push), and one an earlier page
 * showed (`shownAt` before `shownBefore`: a page whose push turns on; a ring still going is shown
 * again by that page). A push's own incoming call carries neither and is closed by its own timer.
 */
export function closeStaleRings(
  open: readonly { readonly data?: unknown; close(): void }[],
  now: number,
  shownBefore = Number.NEGATIVE_INFINITY,
): void {
  for (const shown of open) {
    const data = shown.data as
      { kind?: unknown; ringEndsAt?: unknown; shownAt?: unknown } | null | undefined;
    if (data?.kind !== 'incoming_call') continue;
    const ended = typeof data.ringEndsAt === 'number' && data.ringEndsAt <= now;
    const earlier = typeof data.shownAt === 'number' && data.shownAt < shownBefore;
    if (ended || earlier) shown.close();
  }
}

/** A canonical UUID, the form every id of the protocol has (lower case on the wire). */
const UUID = /^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/;

/** The id in its canonical lower-case form, or `undefined` when `value` is not one. */
export function idOf(value: unknown): string | undefined {
  if (typeof value !== 'string') return undefined;
  // eslint-disable-next-line no-restricted-syntax -- an id is ASCII hex, not text a person reads
  const lower = value.toLowerCase();
  return UUID.test(lower) ? lower : undefined;
}
