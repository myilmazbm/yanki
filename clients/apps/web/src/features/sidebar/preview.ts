/**
 * The short form of a message body for one line of the conversation list: the K12 Markdown subset
 * read as plain text (markers dropped, a link's text kept, mention tokens as `@name`), whitespace
 * collapsed, cut to a length the row can show. Never HTML: the result is a string React prints.
 */

/** Longer bodies are cut here (the row truncates visually anyway; this bounds the work). */
const MAX_CODE_POINTS = 140;
const READ_LIMIT = 2_000;

const MENTION = /<@([\w-]+)>/g;

/**
 * `nameOf` turns a mention token's id into the name to show (`everyone` is passed as is); it is
 * called only for tokens that survive the cut at {@link READ_LIMIT}.
 */
export function shortForm(body: string, nameOf: (id: string) => string): string {
  let text = body.length > READ_LIMIT ? body.slice(0, READ_LIMIT) : body;
  text = text
    // Fenced code: keep the code, drop the fence and its info string.
    .replace(/^ {0,3}(?:```|~~~)[^\n]*$/gm, '')
    // Block quotes, list markers and heading-like hashes at a line start.
    .replace(/^ {0,3}>\s?/gm, '')
    .replace(/^ {0,3}(?:[-*+]|\d{1,9}[.)])\s+/gm, '')
    // Links and autolinks: the text the reader sees.
    .replace(/\[([^\]\n]*)\]\([^)\n]*\)/g, '$1')
    .replace(/<((?:https?|mailto):[^>\s]+)>/gi, '$1')
    // Mention tokens before the emphasis markers (an id has no markers, a name might).
    .replace(MENTION, (_token, id: string) => `@${nameOf(id)}`)
    // Emphasis, strike-through and inline code markers; an escaped character stays.
    .replace(
      /\\([\\`*_~[\]()<>#+\-.!|])|[*_~`]+/g,
      (_marker, escaped: string | undefined) => escaped ?? '',
    )
    .replace(/\s+/g, ' ')
    .trim();
  const codePoints = Array.from(text);
  return codePoints.length > MAX_CODE_POINTS
    ? `${codePoints.slice(0, MAX_CODE_POINTS).join('').trimEnd()}…`
    : text;
}
