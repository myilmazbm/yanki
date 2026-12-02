// The seat's matching rules, apart from the browser so that they can be pinned by tests: what an
// agent's words ("open Genel", "react açık faturaları 👍", "click Genel 4 okunmamış mesaj") pick
// on the screen, and what the answer says about it. Nothing here touches a page.

/** Folds case the Turkish way and dotless i into i, and collapses white space. */
export function fold(text: string): string {
  return text
    .normalize('NFC')
    .toLocaleLowerCase('tr-TR')
    .replaceAll('ı', 'i')
    .replace(/\s+/g, ' ')
    .trim();
}

/**
 * A title folded for comparison: the separators a channel's team may be shown with ("Genel ·
 * Operasyon O1", "Genel / Operasyon O1", P20 (fz)) count as white space.
 */
export function foldTitle(text: string): string {
  return fold(text.replace(/[·•|/]/g, ' '));
}

const TIME = [
  /^\d{1,2}[:.]\d{2}$/, // 14:05
  /^\d{1,2}[./-]\d{1,2}([./-]\d{2,4})?$/, // 28.11.2026, 28.11
  /^\d{1,2} \p{L}+( \d{4})?$/u, // 28 Kas 2026
  /^(dün|yesterday)$/,
  /^(pazartesi|salı|çarşamba|perşembe|cuma|cumartesi|pazar)$/,
  /^(monday|tuesday|wednesday|thursday|friday|saturday|sunday)$/,
];

/** The list's time of a last message ("14:05", "Dün", a weekday, a date). */
export function looksLikeListTime(text: string): boolean {
  const folded = text.trim().toLocaleLowerCase('tr-TR');
  return TIME.some((pattern) => pattern.test(folded));
}

/** One row of the chat list as the screen shows it. */
export interface ListRow {
  /** The texts of the row's first line in order (name, a team beside it, the time). */
  readonly line: readonly string[];
  /** The row's second line (the last message's short form). */
  readonly preview: string;
  /** The row's address (`/chat/<id>`). */
  readonly href: string;
}

export interface Titled {
  /** The conversation's name as the row shows it ("Genel", "Genel · Operasyon O1"). */
  readonly title: string;
  /** Its own name alone, before any team beside it. */
  readonly name: string;
}

/** The row's title: its first line without the time at its end. */
export function rowTitle(line: readonly string[]): Titled {
  const parts = line.map((part) => part.replace(/\s+/g, ' ').trim()).filter((part) => part !== '');
  if (parts.length >= 2 && looksLikeListTime(parts.at(-1) ?? '')) parts.pop();
  const words = parts
    .map((part) => part.replace(/^[\s·•|/]+|[\s·•|/]+$/g, ''))
    .filter((part) => part !== '');
  // The team may come in the same text as the name ("Genel · Operasyon O1") or beside it.
  const name = (words[0] ?? '').split(/\s+[·•|/]\s+/)[0] ?? '';
  return { title: words.join(' · '), name };
}

export type Tier = 'exact' | 'partial';

export interface TitleMatch<T> {
  readonly tier: Tier | null;
  readonly matches: readonly T[];
}

/**
 * The rows whose title is the fragment (the whole title, or the conversation's own name before
 * a team beside it), else the rows whose title contains it. Never the preview, the time, a
 * presence word or a count: only the title.
 */
export function matchTitles<T extends Titled>(fragment: string, rows: readonly T[]): TitleMatch<T> {
  const wanted = foldTitle(fragment);
  if (wanted === '') return { tier: null, matches: [] };
  const exact = rows.filter(
    (row) => foldTitle(row.title) === wanted || foldTitle(row.name) === wanted,
  );
  if (exact.length > 0) return { tier: 'exact', matches: exact };
  const partial = rows.filter((row) => foldTitle(row.title).includes(wanted));
  return { tier: partial.length > 0 ? 'partial' : null, matches: partial };
}

/** A title match with what it was made of: the fragment, and the pick (`#n`) when there is one. */
export interface TitlePick<T> extends TitleMatch<T> {
  readonly fragment: string;
  readonly pick: number | null;
}

/**
 * `open`'s words against the rows: a trailing `#n` is first read as part of the title (a group
 * "Sprint #2"), and only when no title is exactly that is it taken as a pick among the rest.
 */
export function findTitles<T extends Titled>(
  words: readonly string[],
  rows: readonly T[],
): TitlePick<T> {
  const split = splitPick(words);
  if (split.pick !== null) {
    const whole = words.join(' ').trim();
    const asTitle = matchTitles(whole, rows);
    if (asTitle.tier === 'exact') return { ...asTitle, fragment: whole, pick: null };
  }
  const fragment = split.words.join(' ').trim();
  return { ...matchTitles(fragment, rows), fragment, pick: split.pick };
}

/** A trailing `#n` that picks the n-th of several candidates (from 1). */
export function splitPick(words: readonly string[]): { words: string[]; pick: number | null } {
  const list = [...words];
  const last = list.at(-1);
  const alone = last === undefined ? null : /^#(\d+)$/.exec(last);
  if (alone?.[1] !== undefined) {
    list.pop();
    return { words: list, pick: Number(alone[1]) };
  }
  const inside = last === undefined ? null : /^(.*\S)\s+#(\d+)$/.exec(last);
  if (inside?.[1] !== undefined && inside[2] !== undefined) {
    list[list.length - 1] = inside[1];
    return { words: list, pick: Number(inside[2]) };
  }
  return { words: list, pick: null };
}

function escape(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

/**
 * Accessible-name patterns for `click`, most precise first: the whole name, the whole name with
 * any number where the given name has one (a count that moved: "Genel 4 okunmamış mesaj" is found
 * when it reads 9), then the same two as a part of the name. Case does not count.
 */
export function namePatterns(name: string): RegExp[] {
  const text = name.replace(/\s+/g, ' ').trim();
  const plain = escape(text).replace(/ /g, '\\s+');
  // Only a number standing alone counts ("Genel 4 okunmamış"), never digits in a word ("O1").
  const counted = plain.replace(/(?<![\p{L}\d])\d+(?![\p{L}\d])/gu, '\\d+');
  const patterns = [new RegExp(`^\\s*${plain}\\s*$`, 'i')];
  if (counted !== plain) patterns.push(new RegExp(`^\\s*${counted}\\s*$`, 'i'));
  patterns.push(new RegExp(plain, 'i'));
  if (counted !== plain) patterns.push(new RegExp(counted, 'i'));
  return patterns;
}

/** The accessible name on the first line of an element's aria snapshot (`- link "Genel":`). */
export function snapshotName(snapshot: string): string | null {
  const first = snapshot.split('\n')[0] ?? '';
  const double = /^- [\w-]+ "((?:[^"\\]|\\.)*)"/.exec(first);
  if (double?.[1] !== undefined) {
    try {
      return JSON.parse(`"${double[1]}"`) as string;
    } catch {
      return double[1];
    }
  }
  const single = /^- [\w-]+ '((?:[^']|'')*)'/.exec(first);
  if (single?.[1] !== undefined) return single[1].replaceAll("''", "'");
  return null;
}

/** One message on the screen. */
export interface ShownMessage {
  /** "Ozan Pilotoğlu, 05:36", the row's own label. */
  readonly label: string;
  /** The message's text (its body, not the label, the state or the reactions). */
  readonly body: string;
  readonly pane: 'timeline' | 'thread';
  /** The thread pane's first message: the thread's root, which the timeline shows too. */
  readonly root?: boolean;
}

/** The messages whose text contains the fragment (case and white space do not count). */
export function messagesContaining<T extends ShownMessage>(
  fragment: string,
  rows: readonly T[],
): T[] {
  const wanted = fold(fragment);
  if (wanted === '') return [];
  return rows.filter((row) => fold(row.body).includes(wanted));
}

/**
 * How many different messages `matching` holds: the thread pane's copy of a root that the
 * timeline also shows counts once; two messages that read alike (same sender, minute and text)
 * still count twice.
 */
export function distinctMessages(
  matching: readonly ShownMessage[],
  all: readonly ShownMessage[],
): number {
  const copies = matching.filter(
    (row) =>
      row.pane === 'thread' &&
      row.root === true &&
      all.some(
        (other) =>
          other.pane === 'timeline' && other.label === row.label && other.body === row.body,
      ),
  );
  return matching.length - copies.length;
}

/** The start of a text for an answer, on one line. */
export function excerpt(text: string, length = 60): string {
  const line = text.replace(/\s+/g, ' ').trim();
  return line.length <= length ? line : `${line.slice(0, length - 1)}…`;
}

export function describeMessage(row: ShownMessage): string {
  const where = row.pane === 'thread' ? ' in the thread pane' : '';
  return `${row.label}${where}: "${excerpt(row.body)}"`;
}

/** One piece of a text to write: plain text, a line break (Shift+Enter) or a mention. */
export type Piece =
  | { readonly kind: 'text'; readonly text: string }
  | { readonly kind: 'break' }
  | { readonly kind: 'mention'; readonly name: string };

/**
 * Splits a text to write: `@[Full Name]` is a mention; a line break, or the two characters `\n`,
 * is a new line in the same message.
 */
export function pieces(text: string): Piece[] {
  const out: Piece[] = [];
  for (const part of text.split(/(@\[[^\]]+\])/)) {
    const mention = /^@\[([^\]]+)\]$/.exec(part);
    if (mention?.[1] !== undefined) {
      out.push({ kind: 'mention', name: mention[1].trim() });
      continue;
    }
    const lines = part.split(/\r\n|\r|\n|\\n/);
    lines.forEach((line, index) => {
      if (index > 0) out.push({ kind: 'break' });
      if (line !== '') out.push({ kind: 'text', text: line });
    });
  }
  return out;
}

/** The text the field should hold once the pieces are in (a mention reads "@Full Name"). */
export function expectedText(list: readonly Piece[]): string {
  return list
    .map((piece) =>
      piece.kind === 'text' ? piece.text : piece.kind === 'break' ? '\n' : `@${piece.name}`,
    )
    .join('');
}

/** The field holds the text (white space aside: a picked mention may bring its own space). */
export function holdsText(value: string, expected: string): boolean {
  const squeeze = (text: string) => text.replace(/\s+/g, '');
  return squeeze(value) === squeeze(expected);
}
