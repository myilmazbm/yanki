import { normalizeId } from '@yanki/hooks';

const UUID = /[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}/gi;

/**
 * The conversation and the message a message link names (P20 (b): a participant copies it from
 * the message menu; it carries the conversation id, then the message id). Read loosely, whatever
 * the link's exact shape: the first two distinct ids in it, in that order. A text with fewer or
 * more ids is not a link (`undefined`): the panel never guesses which message to remove.
 *
 * Temporary: m3-web-features defines the link's format and its strict parser
 * (`data/messageLink.ts`, `parseMessageLink`). When both packages are merged the panel imports
 * that module directly (not through `data/index.ts`) and this file and its test go.
 */
export function parseMessageLink(
  text: string,
): { conversationId: string; messageId: string } | undefined {
  const ids = [
    ...new Set(Array.from(text.matchAll(UUID), (match) => normalizeId(match.at(0) ?? ''))),
  ];
  if (ids.length !== 2) return undefined;
  const [conversationId, messageId] = ids;
  if (conversationId === undefined || messageId === undefined) return undefined;
  return { conversationId, messageId };
}
