/**
 * The link to one message (docs/m3-plan.md P20 (b)): a participant copies it from a message's menu
 * and the admin panel's message removal takes it. It is the conversation route's jump address
 * (`/chat/<conversationId>?seq=<seq>`, the one entry point of a jump) with the message's id, so
 * the same link opens the message in its surroundings for a member and names the conversation and
 * the message for the admin panel:
 *
 *   https://yanki.corp.example/chat/<conversationId>?seq=<seq>&message=<messageId>
 *
 * A reply's link also carries `thread=<rootId>`: the main timeline does not show replies, so the
 * route opens the reply's thread and the panel marks it there. A reader of links ignores it.
 */
export interface MessageLink {
  readonly conversationId: string;
  readonly messageId: string;
  readonly seq: bigint;
  /** A reply's root. */
  readonly parentId?: string | undefined;
}

const UUID = /^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/i;

/** The link of a message on the app's origin (`location.origin` in the browser). */
export function formatMessageLink(origin: string, link: MessageLink): string {
  const url = new URL(`/chat/${encodeURIComponent(link.conversationId)}`, origin);
  url.searchParams.set('seq', link.seq.toString());
  url.searchParams.set('message', link.messageId);
  if (link.parentId !== undefined) url.searchParams.set('thread', link.parentId);
  return url.toString();
}

/**
 * Reads a message link (pasted text, trimmed): `undefined` when it is not one. The origin is not
 * checked (a link copied on another name of the same installation still names the message).
 */
export function parseMessageLink(text: string): MessageLink | undefined {
  let url: URL;
  try {
    url = new URL(text.trim());
  } catch {
    return undefined;
  }
  const match = /^\/chat\/([^/]+)\/?$/.exec(url.pathname);
  const segment = match?.at(1);
  const conversationId = segment === undefined ? '' : decodeURIComponent(segment);
  const messageId = url.searchParams.get('message') ?? '';
  const seq = url.searchParams.get('seq') ?? '';
  if (!UUID.test(conversationId) || !UUID.test(messageId) || !/^(?!0)\d{1,19}$/.test(seq))
    return undefined;
  return {
    conversationId: canonical(conversationId),
    messageId: canonical(messageId),
    seq: BigInt(seq),
  };
}

/** A UUID as the core keeps it: lower case (ASCII, not text a user reads). */
function canonical(id: string): string {
  // eslint-disable-next-line no-restricted-syntax -- an ASCII UUID
  return id.toLowerCase();
}
