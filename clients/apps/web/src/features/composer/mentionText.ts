import type { MessageMentions } from '@yanki/core';

/**
 * Mentions in the writing field (docs/protocol.md "Mention ve sayaçlar (T4)", "Mesaj gövdesinin
 * biçimi (K12)"). The field shows a picked person as `@Name`; what is sent is the body with the
 * token `<@id>` in that place (`<@everyone>` for everyone) and the typed list. A label the user
 * edits away (a letter deleted) is no longer a mention: it is sent as the text it has become.
 */

/** A person (or everyone) picked in the field, with the label the field shows. */
export interface PickedMention {
  /** A canonical (lowercase) user id, or `everyone`. */
  readonly id: string;
  /** What the field shows, `@` included. */
  readonly label: string;
}

const TOKEN = /<@([\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}|everyone)>/g;
/** A letter, a digit or a joining mark: a label followed by one is part of a longer word. */
const WORD = /[\p{L}\p{N}\p{M}_]/u;

/**
 * The field's text of a body: each recognised token (canonical, not escaped with a backslash)
 * becomes its label. With a typed list (`mentions`, an edit), only the listed ones are mentions
 * (the others stay as their source text, as the renderer draws them); without one (a draft, which
 * the field wrote itself) every token is.
 */
export function fromWire(
  body: string,
  mentions: MessageMentions | undefined,
  label: (id: string) => string,
): { readonly text: string; readonly picked: readonly PickedMention[] } {
  const picked = new Map<string, PickedMention>();
  const text = body.replace(TOKEN, (token: string, id: string, offset: number) => {
    if (offset > 0 && body[offset - 1] === '\\') return token;
    const listed =
      mentions === undefined ||
      (id === 'everyone' ? mentions.everyone : mentions.userIds.includes(id));
    if (!listed) return token;
    const mention = picked.get(id) ?? { id, label: uniqueLabel(label(id), id, picked) };
    picked.set(id, mention);
    return mention.label;
  });
  return { text, picked: [...picked.values()] };
}

/** A label no other picked person has: a second "Ali" gets a short part of its id. */
export function uniqueLabel(
  wanted: string,
  id: string,
  picked: ReadonlyMap<string, PickedMention> | readonly PickedMention[],
): string {
  const taken = [...picked.values()].some(
    (mention) => mention.id !== id && mention.label === wanted,
  );
  return taken ? `${wanted} (${id.slice(-4)})` : wanted;
}

/**
 * The body and the typed list of the field's text: every picked label still present as a whole
 * word becomes its token (longest labels first, so `@Ali Veli` wins over `@Ali`), and the list
 * holds the people found, in the order they were picked.
 */
export function toWire(
  text: string,
  picked: readonly PickedMention[],
): { readonly body: string; readonly mentions: MessageMentions } {
  const found = new Set<string>();
  let body = text;
  const byLength = [...picked].sort((a, b) => b.label.length - a.label.length);
  for (const mention of byLength) {
    const token = `<@${mention.id}>`;
    let from = 0;
    let out = '';
    for (;;) {
      const at = body.indexOf(mention.label, from);
      if (at < 0) break;
      const end = at + mention.label.length;
      const before = at === 0 ? '' : (body[at - 1] ?? '');
      const after = body[end] ?? '';
      if (!WORD.test(before) && before !== '\\' && !WORD.test(after)) {
        out += body.slice(from, at) + token;
        found.add(mention.id);
      } else {
        out += body.slice(from, end);
      }
      from = end;
    }
    body = out + body.slice(from);
  }
  const userIds = picked
    .filter((mention) => mention.id !== 'everyone' && found.has(mention.id))
    .map((mention) => mention.id);
  return { body, mentions: { userIds, everyone: found.has('everyone') } };
}

/** The `@query` being typed before the caret, or `undefined` when there is none. */
export interface MentionQuery {
  /** Index of the `@`. */
  readonly start: number;
  /** What follows the `@` up to the caret. */
  readonly query: string;
}

/** A query longer than this is not a name being typed. */
const MAX_QUERY = 40;

export function mentionQuery(text: string, caret: number): MentionQuery | undefined {
  const from = Math.max(0, caret - MAX_QUERY - 1);
  const at = text.lastIndexOf('@', caret - 1);
  if (at < from) return undefined;
  const before = at === 0 ? '' : (text[at - 1] ?? '');
  if (WORD.test(before) || before === '\\' || before === '`') return undefined;
  const query = text.slice(at + 1, caret);
  // A name has single spaces between its words; a line break or two spaces end it.
  if (/\n|\s\s|^\s/.test(query)) return undefined;
  return { start: at, query };
}

/** The text with `@query` replaced by the label and a space; the caret goes after the space. */
export function insertMention(
  text: string,
  query: MentionQuery,
  caret: number,
  label: string,
): { readonly text: string; readonly caret: number } {
  const next = `${text.slice(0, query.start)}${label} ${text.slice(caret)}`;
  return { text: next, caret: query.start + label.length + 1 };
}

/** Two typed lists are the same (ids as a set, and `everyone`). */
export function sameMentions(a: MessageMentions | undefined, b: MessageMentions): boolean {
  const left = a ?? { userIds: [], everyone: false };
  if (left.everyone !== b.everyone || left.userIds.length !== b.userIds.length) return false;
  const ids = new Set(left.userIds);
  return b.userIds.every((id) => ids.has(id));
}
