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
 * (the others stay as their source text, as the renderer draws them); without one every token is.
 * A draft is not read through this ({@link fromDraft}).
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

/**
 * A draft with mentions starts with this (a NUL cannot be typed into the field), then the JSON of
 * {@link FieldDraft}. A draft without one is the field's text as it is.
 */
const DRAFT_MARK = '\u0000mentions:1\u0000';

/** What a draft keeps: the field's own text and the people picked in it, labels included. */
interface FieldDraft {
  readonly text: string;
  readonly picked: readonly PickedMention[];
}

/**
 * The draft of the field: its text as the user sees it, and the picked people whose labels are
 * still in it. It is not the wire form: text the user typed that looks like a token (`<@everyone>`)
 * stays text when the draft comes back, and a label keeps the name it was picked with.
 */
export function toDraft(text: string, picked: readonly PickedMention[]): string {
  if (text.trim() === '') return '';
  if (picked.length === 0) return text;
  const { mentions } = toWire(text, picked);
  const kept = picked.filter((mention) =>
    mention.id === 'everyone' ? mentions.everyone : mentions.userIds.includes(mention.id),
  );
  if (kept.length === 0) return text;
  const draft: FieldDraft = { text, picked: kept.map(({ id, label }) => ({ id, label })) };
  return DRAFT_MARK + JSON.stringify(draft);
}

/** The field's text and picked people of a draft ({@link toDraft}); any other value is text. */
export function fromDraft(draft: string): FieldDraft {
  if (!draft.startsWith(DRAFT_MARK)) return { text: draft, picked: [] };
  // A damaged draft: nothing of it is a mention.
  const damaged = { text: draft.slice(DRAFT_MARK.length), picked: [] };
  try {
    const parsed = JSON.parse(draft.slice(DRAFT_MARK.length)) as Partial<FieldDraft> | null;
    if (typeof parsed?.text !== 'string' || !Array.isArray(parsed.picked)) return damaged;
    const picked = (parsed.picked as unknown[]).filter(
      (mention): mention is PickedMention =>
        typeof mention === 'object' &&
        mention !== null &&
        typeof (mention as PickedMention).id === 'string' &&
        typeof (mention as PickedMention).label === 'string',
    );
    return { text: parsed.text, picked };
  } catch {
    return damaged;
  }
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

/** An `@` whose suggestions are closed: Escape was pressed there, or a person was picked. */
export interface ClosedMention {
  /** Index of the `@`. */
  readonly at: number;
  /** The picked label; closed while it stands there as a whole word. Empty after Escape. */
  readonly label: string;
}

/** Whether the suggestions of the `@` at `start` are closed. */
export function isClosed(text: string, closed: readonly ClosedMention[], start: number): boolean {
  return closed.some(
    ({ at, label }) =>
      at === start && text.startsWith(label, at) && !WORD.test(text[at + label.length] ?? ''),
  );
}

/**
 * The closed ones of a text put in the field whole (a draft, an edit): where each picked label
 * stands last, so a text that ends in a mention comes back with its list closed.
 */
export function closedLabels({ text, picked }: FieldText): ClosedMention[] {
  return picked.map(({ label }) => ({ at: text.lastIndexOf(label), label }));
}

/** What the field holds: its text and picked people, the caret, the closed `@`s. */
export interface FieldState extends FieldText {
  readonly caret: number;
  readonly closed: readonly ClosedMention[];
  /**
   * The index of the space the last pick added, while the field still holds what the pick left and
   * the caret has not moved (P20 fl); any input or caret move forgets it.
   */
  readonly space?: number | undefined;
}

/**
 * The field after one input, which replaces what lies between the caret before it and the caret
 * after it: a closed `@` in the replaced part is gone (one typed there again is a new one), one
 * after it moves with its text.
 */
export function edited(before: FieldState, text: string, caret: number): FieldState {
  const by = text.length - before.text.length;
  return {
    text,
    picked: before.picked,
    caret,
    closed: before.closed.flatMap((mention) =>
      mention.at < Math.min(before.caret, caret)
        ? mention
        : mention.at < caret - by
          ? []
          : { ...mention, at: mention.at + by },
    ),
  };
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

/**
 * Characters that, typed right after a pick, take the place of the space the pick added
 * (docs/m3-plan.md P20 fl): closing punctuation and the apostrophe of a Turkish suffix.
 */
const CLOSING = new Set(['.', ',', ';', ':', '!', '?', ')', "'", '\u2019']);

/**
 * The field after one input that followed a pick at once (P20 fl): `before` is the text the pick
 * left, `space` the index of the space it added after the label (the caret was after it), `after`
 * and `caret` the text and caret after the input. When the input typed one closing character
 * ({@link CLOSING}) at the caret, the space goes and the character follows the label
 * ("@Ad Soyad." and "@Ad Soyad'a"); any other input gives `undefined` and the text stays.
 */
export function dropPickSpace(
  before: string,
  space: number,
  after: string,
  caret: number,
): { readonly text: string; readonly caret: number } | undefined {
  if (before[space] !== ' ' || after.length !== before.length + 1 || caret !== space + 2)
    return undefined;
  const typed = after[space + 1] ?? '';
  if (!CLOSING.has(typed)) return undefined;
  if (after.slice(0, space + 1) !== before.slice(0, space + 1)) return undefined;
  if (after.slice(space + 2) !== before.slice(space + 1)) return undefined;
  return { text: after.slice(0, space) + after.slice(space + 1), caret: space + 1 };
}

/** Two typed lists are the same (ids as a set, and `everyone`). */
export function sameMentions(a: MessageMentions | undefined, b: MessageMentions): boolean {
  const left = a ?? { userIds: [], everyone: false };
  if (left.everyone !== b.everyone || left.userIds.length !== b.userIds.length) return false;
  const ids = new Set(left.userIds);
  return b.userIds.every((id) => ids.has(id));
}

/** The field's text with its picked people. */
export interface FieldText {
  readonly text: string;
  readonly picked: readonly PickedMention[];
}

/**
 * The field after a send that could not be queued: the failed text comes back. When the user has
 * typed again since (the field is no longer blank), nothing of the new typing is overwritten: the
 * failed text goes above it, on its own line, and `offset` says how far the new text moved (to
 * keep the caret where the user was). The picked people of both are kept; a failed one whose
 * label the field now gives to someone else stays text (it cannot name two people).
 */
export function putBack(
  failed: FieldText,
  current: FieldText,
): FieldText & { readonly offset: number } {
  if (current.text.trim() === '') return { ...failed, offset: 0 };
  const ids = new Set(current.picked.map((mention) => mention.id));
  const labels = new Set(current.picked.map((mention) => mention.label));
  const picked = [
    ...current.picked,
    ...failed.picked.filter((mention) => !ids.has(mention.id) && !labels.has(mention.label)),
  ];
  const prefix = `${failed.text}\n`;
  return { text: prefix + current.text, picked, offset: prefix.length };
}
