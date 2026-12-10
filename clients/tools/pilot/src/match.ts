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
  /^\d{1,2}[:.]\d{2}(\s?[ap]\.?m\.?)?$/, // 14:05, 7:25 AM (\s takes the narrow no-break space)
  /^\d{1,2}[./-]\d{1,2}([./-]\d{2,4})?$/, // 28.11.2026, 28.11
  /^\d{1,2} \p{L}+( \d{4})?$/u, // 28 Kas 2026
  /^(dün|yesterday)$/,
  /^(pazartesi|salı|çarşamba|perşembe|cuma|cumartesi|pazar)$/,
  /^(monday|tuesday|wednesday|thursday|friday|saturday|sunday)$/,
];

/** The list's time of a last message ("14:05", "7:25 AM", "Dün", a weekday, a date). */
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

/**
 * A pick as the answers print it: always in quotes ("#2"). A word that starts with # after a
 * space is a comment to the shell (Git Bash and PowerShell alike) and never reaches the seat, so
 * no answer shows the number without its quotes (P20 (gy) 6).
 */
export function pickWord(n: number | 'n'): string {
  return `"#${String(n)}"`;
}

/** Why the number is quoted, said once in every refusal that asks for one. */
export const QUOTE_THE_PICK =
  'the number goes in quotes as shown: without them the shell takes it for a comment and drops it, and the seat gets the command without it';

/**
 * A team picked among several of the same name, in the form `add-people` and `new-channel` take
 * it: the number inside the team name's quotes ("Satış O3 #2"), not a word of its own.
 */
export function teamPick(name: string, n: number | 'n'): string {
  return `"${name} #${String(n)}"`;
}

/** A word that is only a pick ("#2"): after a team name it belongs inside the name's quotes. */
export function isLonePick(word: string | undefined): boolean {
  return word !== undefined && /^#\d+$/.test(word.trim());
}

/** The refusal of a team command whose pick follows the team name as a word of its own. */
export function lonePickAsk(command: string, team: string, word: string): string {
  return `"${word.trim()}" follows the team name as a word of its own; nothing was done. The number goes inside the team name's quotes: ${command} ${teamPick(team, Number(word.trim().slice(1)))} ...`;
}

/** The refusal that lists several candidates and asks for a number. */
export function pickAsk(command: string): string {
  return `Pick one with ${command} ${pickWord('n')}, n from the list below (${QUOTE_THE_PICK})`;
}

/**
 * The names that cannot be a person's full name: a single word. The shell splits unquoted
 * names into words, and the people search then waits for a person called "Pilotoğlu".
 */
export function singleWordNames(names: readonly string[]): string[] {
  return names.filter((name) => name.trim() !== '' && !/\S\s+\S/.test(name.trim()));
}

/** The refusal of `add-people` and `new-group` given single words where full names belong. */
export function fullNamesAsk(example: string, words: readonly string[]): string {
  return `${words.map((word) => `"${word}"`).join(', ')} ${words.length === 1 ? 'is a single word' : 'are single words'}, not a full name; nothing was done. Give each full name in its own quotes (${example}): without them the shell splits a name into words`;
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

/** A name with every number standing alone as `#` ("3 yeni mesaj" and "5 yeni mesaj" alike). */
function shape(name: string): string {
  return fold(name).replace(/(?<![\p{L}\d])\d+(?![\p{L}\d])/gu, '#');
}

/**
 * Whether `name` is one of the names a control takes (the timeline's button for the newest
 * messages reads "En yeni mesajlara git", or "3 yeni mesaj" once new messages arrived): the whole
 * name, case aside, any count.
 */
export function sameControl(name: string, family: readonly string[]): boolean {
  const wanted = shape(name);
  return wanted !== '' && family.some((member) => shape(member) === wanted);
}

/** One pattern that takes any of a control's names as the whole accessible name, any count. */
export function familyPattern(family: readonly string[]): RegExp {
  const wholes = family.map((member) => {
    const whole = namePatterns(member).filter((pattern) => pattern.source.startsWith('^'));
    return (whole.at(-1) ?? new RegExp('(?!)')).source;
  });
  return new RegExp([...new Set(wholes)].map((source) => `(?:${source})`).join('|'), 'i');
}

/** An accessible name that is exactly one of `names` (a label in either language). */
export function exactly(names: readonly string[]): RegExp {
  return new RegExp(`^\\s*(?:${[...new Set(names)].map(escape).join('|')})\\s*$`);
}

/** Whether one of an element's texts (its label, its text) is one of `names`, case aside. */
export function namedAs(texts: readonly string[], names: readonly string[]): boolean {
  const wanted = new Set(names.map(fold).filter((name) => name !== ''));
  return texts.some((text) => wanted.has(fold(text)));
}

/**
 * Whether a `press` key activates the focused control: Space, and Enter with or without a
 * modifier (a menu item takes Enter whatever the modifier; a button takes Shift+Enter too).
 */
export function activatesControl(key: string): boolean {
  return key === 'Space' || key.endsWith('Enter');
}

/** What `click` found nothing for, and what the screen showed about it. */
export interface ClickMiss {
  readonly name: string;
  /** Elements with that name that are on the page but not shown. */
  readonly hidden: number;
  /** The name is one of a message's own buttons ("Diğer işlemler", "Tepki ekle", ...). */
  readonly rowAction: boolean;
  /**
   * The name is the timeline's button for the newest messages: its two names in the page's
   * language (no new message, some new messages); null for any other name.
   */
  readonly newest: readonly [string, string] | null;
}

/** The answer when `click` found nothing: the reason the screen gives, not a guess. */
export function clickMiss(miss: ClickMiss): string {
  const none = `nothing clickable named "${miss.name}" is on the screen now`;
  if (miss.newest !== null)
    return `${none}: the timeline's button for the newest messages ("${miss.newest[0]}", or "${miss.newest[1]}" once new messages arrived) shows only while the open conversation is scrolled away from its newest messages; it is not shown, so the conversation is at its newest messages (or none is open)`;
  if (miss.rowAction)
    return `${none}: a message's own buttons show only with the message (use react, thread, menu, edit or delete)`;
  if (miss.hidden > 0)
    return `${none}: ${miss.hidden === 1 ? 'one thing with that name is' : `${String(miss.hidden)} things with that name are`} on the page but hidden (in a closed panel or menu, or under a dialog)`;
  return `${none} (look again: a name that carries a count or a state can change between look and click; click follows a changed count, not changed words)`;
}

/**
 * A copied text as an answer prints it: the whole address, only when it is one of the pilot's own
 * server (`origin`), rebuilt from that origin so that nothing else (a user name, another host) can
 * be printed; null for anything else.
 */
export function ownAddress(text: string, origin: string): string | null {
  let url: URL;
  try {
    url = new URL(text.trim());
  } catch {
    return null;
  }
  if (url.origin !== origin || url.username !== '' || url.password !== '') return null;
  return `${origin}${url.pathname}${url.search}${url.hash}`;
}

/** The language a page states (`<html lang>`) as the rig's catalogs know it; null otherwise. */
export function pageLocale(lang: string | null | undefined): 'tr' | 'en' | null {
  const primary = (lang ?? '').trim().split('-')[0]?.toLowerCase();
  return primary === 'tr' || primary === 'en' ? primary : null;
}

/** `wait`'s longest time, in seconds: well inside a command's own time. */
export const WAIT_MAX_S = 60;

/** `wait <seconds>`: a whole number from 1 to {@link WAIT_MAX_S}; null for anything else. */
export function waitSeconds(given: string | undefined): number | null {
  const text = (given ?? '').trim();
  if (!/^\d{1,3}$/.test(text)) return null;
  const seconds = Number(text);
  return seconds >= 1 && seconds <= WAIT_MAX_S ? seconds : null;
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
  /**
   * "Ozan Pilotoğlu, 05:36", the row's own label, without the word the jump's target carries
   * (", aranan mesaj"): the same message reads alike in the timeline and in the thread pane.
   */
  readonly label: string;
  /**
   * The message's text as drawn (its body, not the label, the state or the reactions), without
   * the hidden word a screen reader hears before a mention ("bahsetme: ").
   */
  readonly body: string;
  /** The text as a screen reader hears it, hidden words included, when it differs from `body`. */
  readonly spoken?: string;
  readonly pane: 'timeline' | 'thread';
  /** The thread pane's first message: the thread's root, which the timeline shows too. */
  readonly root?: boolean;
  /** The message a search hit, a link or an activity item opened, marked as such on the screen. */
  readonly jumpTarget?: boolean;
}

/**
 * A text without the hidden pieces a screen reader hears (each removed once, in order): the
 * drawn text of a message whose mentions carry "bahsetme: " for the screen reader.
 */
export function withoutHidden(text: string, hidden: readonly string[]): string {
  let rest = text;
  for (const piece of hidden) {
    const word = piece.trim();
    if (word === '') continue;
    // The browser may set a visually hidden word on a line of its own: any white space after it.
    rest = rest.replace(new RegExp(`${word.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\s*`), '');
  }
  return rest;
}

/** A row's label without a word it carries at its end (", aranan mesaj" in either language). */
export function labelWithout(label: string, words: readonly string[]): string {
  let text = label.replace(/\s+/g, ' ').trim();
  for (const word of words) {
    const tail = `, ${word}`;
    if (word !== '' && text.endsWith(tail)) text = text.slice(0, -tail.length);
  }
  return text;
}

/**
 * The messages whose text contains the fragment (case and white space do not count): the text as
 * drawn, or as a screen reader hears it (an agent may copy "bahsetme: @Ad Soyad" from the screen).
 */
export function messagesContaining<T extends ShownMessage>(
  fragment: string,
  rows: readonly T[],
): T[] {
  const wanted = fold(fragment);
  if (wanted === '') return [];
  return rows.filter(
    (row) =>
      fold(row.body).includes(wanted) ||
      (row.spoken !== undefined && fold(row.spoken).includes(wanted)),
  );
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
  const marked = row.jumpTarget === true ? ' (marked as the message you opened)' : '';
  return `${row.label}${where}${marked}: "${excerpt(row.body)}"`;
}

/** The app's words for the state of an own write (a send, an edit, a delete), in one language. */
export interface StateWords {
  /** On its way while the connection is open: "Gönderiliyor", "Kaydediliyor", "Siliniyor". */
  readonly onItsWay: readonly string[];
  /** Waiting for the connection: "Bağlantı gelince gönderilecek / kaydedilecek / silinecek". */
  readonly queued: readonly string[];
  /** A send the server did not take: "Gönderilemedi". */
  readonly failed: string;
}

/**
 * - `settled`: the row says nothing is waiting (sent, saved, deleted);
 * - `on-its-way`: the app sent it and waits for the server, with the connection open;
 * - `queued`: the app holds it until the connection is back (neither done nor failed);
 * - `failed`: the server did not take a send.
 */
export type WriteState = 'settled' | 'on-its-way' | 'queued' | 'failed';

/**
 * What a row's text (its own words, the body taken out) says about an own write. A failure wins,
 * then waiting for the connection, then being on its way.
 */
export function writeState(text: string, words: StateWords): WriteState {
  const folded = fold(text);
  const has = (word: string) => word !== '' && folded.includes(fold(word));
  if (has(words.failed)) return 'failed';
  if (words.queued.some(has)) return 'queued';
  if (words.onItsWay.some(has)) return 'on-its-way';
  return 'settled';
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

/**
 * A failure as the journal keeps it: Playwright's first line, the step its call log says it waited
 * for (the locator) and the log's last line (what stood in the way), at most 600 characters. No
 * message body: the quoted text of a locator that matches by text or description (`getByText`,
 * `hasText`, `description`, the `internal:` selector forms, an `aka` suggestion) and an element's
 * own text are cut out.
 */
export function shortError(error: unknown): string {
  const lines = messageLines(error);
  const waited = lines.find((line) => line.startsWith('- waiting for'));
  // The call log's last line that is not the library's retry rhythm, its elements reduced.
  const last = callLogTail(error, 1)[0] ?? (lines.length > 2 ? lines.at(-1) : undefined);
  return [lines[0] ?? '', waited, last]
    .filter((line): line is string => line !== undefined && line !== '')
    .map(redact)
    .join(' | ')
    .slice(0, 600);
}

/**
 * The escapes Playwright dims its call log with: left in, they hid every call-log line from
 * {@link shortError} for the whole M3 pilot week (a line read `\x1b[2m  - waiting for …`).
 */
const ANSI = new RegExp(`${String.fromCharCode(27)}\\[[0-9;]*m`, 'g');

/** The error's message as trimmed lines, the terminal's escapes and the empty lines taken out. */
function messageLines(error: unknown): string[] {
  const text = error instanceof Error ? error.message : String(error);
  return text
    .replace(ANSI, '')
    .split('\n')
    .map((line) => line.trim())
    .filter((line) => line !== '');
}

/**
 * No message body and no name a person gave in what the journal keeps of a locator or an element
 * (see shortError): besides text and descriptions, the name of a link, an option or a heading is
 * cut out (a conversation's or a team's title, a person's name in a picker); the rig's other
 * names (buttons, groups, fields) are the app's own words.
 */
function redact(line: string): string {
  return line
    .replace(
      /(getByText\(|has(?:Not)?Text:\s*|description:\s*)(['"/])(?:\.|(?!\2).)*\2[a-z]*/g,
      '$1…',
    )
    .replace(/(internal:(?:has-)?text=|description=)"(?:\.|[^"])*"[is]?/g, '$1…')
    .replace(
      /(getByRole\((['"])(?:link|option|heading)\2,\s*\{\s*name:\s*)(['"/])(?:\.|(?!\3).)*\3[a-z]*/g,
      '$1…',
    )
    .replace(/(internal:role=(?:link|option|heading)\[name=)"(?:\.|[^"])*"[is]?/g, '$1…')
    .replace(/>[^<]+</g, '>…<');
}

/** Attributes of an element in the call log that say what it is and carry nobody's words. */
const KEPT_ATTRIBUTES = new Set(['role', 'data-row', 'data-row-actions', 'class']);

/**
 * An element as the call log prints it (`<button aria-label="…" class="…">text</button>`), reduced
 * to its tag and the attributes that say what it is: its role, its row key, the first words of
 * its class (a covering layer shows itself by them). A label, a title, an address or an element's
 * own text can name a person or quote a message: they are left out.
 */
function elementShape(line: string): string {
  return line.replace(
    /<([a-zA-Z][\w-]*)((?:\s+[\w:-]+(?:="[^"]*")?)*)\s*(\/?)>/g,
    (_, tag, attributes, slash) => {
      const kept: string[] = [];
      for (const match of (attributes as string).matchAll(/([\w:-]+)(?:="([^"]*)")?/g)) {
        const name = match[1] ?? '';
        if (!KEPT_ATTRIBUTES.has(name)) continue;
        const value = match[2];
        if (value === undefined) kept.push(name);
        else
          kept.push(
            `${name}="${name === 'class' ? value.split(/\s+/).slice(0, 6).join(' ') : value}"`,
          );
      }
      return `<${tag as string}${kept.map((each) => ` ${each}`).join('')}${slash as string}>`;
    },
  );
}

/** Lines of a call log that only repeat the library's own rhythm. */
const CALL_LOG_NOISE = [
  /^- retrying \w+ action$/,
  /^- waiting \d+ms$/,
  /^- scrolling into view if needed$/,
  /^- done scrolling$/,
];

/**
 * The tail of Playwright's call log of a failed step (the error's `log`, else the lines after
 * "Call log:" in its message), for the journal: the checks the step waited for and what stood in
 * the way (`- element is not stable`, `- element is not visible`, `- <div class="…"> intercepts
 * pointer events`). The library's retry rhythm is left out and a line it repeats is kept once,
 * where it last came; at most `count` lines, each at most 200 characters, with no message body,
 * no person's label and no element's text (elements are reduced to {@link elementShape}). Empty
 * when the error carries no call log.
 */
export function callLogTail(error: unknown, count = 6): string[] {
  const own = (error as { log?: unknown } | null)?.log;
  const source = Array.isArray(own)
    ? own.map((line) => String(line).replace(ANSI, '').trim())
    : (() => {
        const lines = messageLines(error);
        const start = lines.indexOf('Call log:');
        return start < 0 ? [] : lines.slice(start + 1);
      })();
  const lines = source.filter(
    (line) => line !== '' && !CALL_LOG_NOISE.some((noise) => noise.test(line)),
  );
  const kept: string[] = [];
  for (const line of lines) {
    const at = kept.indexOf(line);
    if (at >= 0) kept.splice(at, 1);
    kept.push(line);
  }
  return kept.slice(-count).map((line) => redact(elementShape(line)).slice(0, 200));
}

/**
 * A step's error with the step's name in front, the call log kept: a person's action with several
 * waits that would otherwise fail with the same words ("locator.waitFor: Timeout 20000ms
 * exceeded.") says which one it was.
 */
export function namedStep(step: string, error: unknown): Error {
  const named = new Error(`${step}: ${error instanceof Error ? error.message : String(error)}`);
  const log = (error as { log?: unknown } | null)?.log;
  if (Array.isArray(log)) Object.assign(named, { log });
  return named;
}
