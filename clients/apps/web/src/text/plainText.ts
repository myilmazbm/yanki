import type { MessageMentions } from '@yanki/core';

/**
 * One line of plain text from a message body (docs/protocol.md "Mesaj gövdesinin biçimi (K12)"),
 * for the places that show a message as a string: the conversation list's last line and the
 * browser notification. The K12 markers are dropped, a link keeps its text, code keeps its text,
 * whitespace collapses, the result is cut. Never HTML: callers print it as a string.
 *
 * Mention tokens follow the protocol's drawing rule ("Belirtecin çizimi"): only the canonical forms
 * (`<@` + a lowercase `8-4-4-4-12` id + `>`, or exactly `<@everyone>`), only outside code and not
 * escaped, and only when the message's typed list names them (`userIds`, `everyone`) become a
 * name; every other token stays its source text, so a body cannot imitate an everyone mention.
 * The timeline's renderer applies the same rule to its nodes.
 */

/** The names a mention is shown with: a user's display name, and the catalog's word for everyone. */
export interface MentionNames {
  readonly user: (userId: string) => string;
  readonly everyone: string;
}

/** Longer bodies are read only up to here (the result is cut much shorter anyway). */
const READ_LIMIT = 2_000;

const FENCE = /^ {0,3}(?:`{3,}|~{3,})/;
const LINE_MARKERS = /^(?: {0,3}>[ \t]?)*(?: {0,3}(?:[-*+]|\d{1,9}[.)])[ \t]+)?/;

const UUID = '[\\da-f]{8}-[\\da-f]{4}-[\\da-f]{4}-[\\da-f]{4}-[\\da-f]{12}';

/**
 * Inline scan, left to right, one alternative per structure: a code span (its text, no tokens),
 * a backslash escape (the escaped character; an escaped `<` is no token), a mention token, an
 * inline link (its text, scanned again), an http(s) autolink (the address), emphasis markers.
 */
const INLINE = new RegExp(
  [
    '(`+)([^`]|[^`][\\s\\S]*?[^`])\\1(?!`)',
    '\\\\([!-/:-@[-`{-~])',
    `<@(${UUID}|everyone)>`,
    '\\[([^\\]\\n]*)\\]\\([^)\\n]*\\)',
    '<([hH][tT][tT][pP][sS]?:[^>\\s]+)>',
    '[*_~`]+',
  ].join('|'),
  'g',
);

export function plainText(
  body: string,
  mentions: MessageMentions | undefined,
  names: MentionNames,
  maxCodePoints: number,
): string {
  const users = new Set(mentions?.userIds ?? []);
  const everyone = mentions?.everyone === true;

  const inline = (text: string): string =>
    text.replace(
      INLINE,
      (
        match: string,
        _run: string | undefined,
        code: string | undefined,
        escaped: string | undefined,
        token: string | undefined,
        linkText: string | undefined,
        autolink: string | undefined,
      ) => {
        if (code !== undefined) return code;
        if (escaped !== undefined) return escaped;
        if (token !== undefined) {
          if (token === 'everyone') return everyone ? `@${names.everyone}` : match;
          return users.has(token) ? `@${names.user(token)}` : match;
        }
        if (linkText !== undefined) return inline(linkText);
        if (autolink !== undefined) return autolink;
        return '';
      },
    );

  const source = body.length > READ_LIMIT ? body.slice(0, READ_LIMIT) : body;
  const parts: string[] = [];
  let prose: string[] = [];
  let fenced = false;
  const flush = () => {
    if (prose.length > 0) parts.push(inline(prose.join('\n')));
    prose = [];
  };
  for (const line of source.split(/\r\n?|\n/)) {
    if (FENCE.test(line)) {
      // A fence line opens or closes a code block; its info string is not shown.
      flush();
      fenced = !fenced;
    } else if (fenced) {
      parts.push(line);
    } else {
      prose.push(line.replace(LINE_MARKERS, ''));
    }
  }
  flush();

  const text = parts.join(' ').replace(/\s+/g, ' ').trim();
  const codePoints = Array.from(text);
  return codePoints.length > maxCodePoints
    ? `${codePoints.slice(0, maxCodePoints).join('').trimEnd()}…`
    : text;
}
