import { flanking, parseBody } from '../../text/format.ts';
import type { Block, Inline } from '../../text/format.ts';

/**
 * A search result's snippet as the page draws it (docs/protocol.md "Arama (M3, T10)", the
 * sentence on `snippet`; P20 (ek)). The server sends a slice of the raw body (at most 200 UTF-16
 * units, cut anywhere) with highlight ranges into it; the page shows it without the marks of the
 * message format (K12: emphasis, strike-through, code, quote and list marks, a link's address)
 * and keeps every highlight on the characters it was on.
 *
 * The format is read by the app's one parser (`text/format.ts`, the timeline draws the same
 * nodes): the highlight boundaries go into the text as two noncharacters before parsing, travel
 * with the characters they stand next to, and split the parser's text into pieces afterwards.
 * A window cut off half of a mark the parser cannot know about; for a snippet that may be such a
 * window, the halves left at its edges are dropped: an emphasis or strike-through run the parser
 * left unmatched that touches an edge or could only open (or only close), a lone backtick run, a
 * link's tail (`](addr`, the rest of a path up to its `)` or `>`), an autolink's `<`, a mention
 * token's half. Text that only looks like a mark (`5 * 3`, `a_b`, an escaped `\*`, `10:30)`)
 * stays. The start is cut only when the window rule says it can be (K9 box: a window starts
 * {@link LEAD} units before its first highlight, or earlier); a snippet whose first highlight is
 * nearer its start, or that has none, begins where the body begins. Likewise the end is cut only
 * when the window can reach past it: a first highlight more than {@link LEAD} units in means the
 * window was moved earlier to fill its 200 units, so it ends where the body ends. Otherwise the end
 * of a snippet of 198 to 200 units cannot be told from a whole body's end and is read as cut.
 *
 * A complete `<@id>` token outside code and not escaped is a person's mention, and a complete
 * `<@everyone>` the shared word for everyone (P20 (ha) 4; protocol.md lets the client draw them so):
 * a search hit carries no typed list, and a snippet draws them as plain words, with no mention
 * styling, no notification and no count. So a member who types the token's text unlisted reads as
 * the word in others' snippets only, the decided cost. An escaped token or one in code stays its
 * source text. A highlight that starts or ends inside a token takes the whole token (a search for
 * `everyone` matches the token's text), so the token is never broken into its characters.
 *
 * Pure: snippet and ranges in, pieces out. Nothing here is HTML: the page prints every piece as
 * text.
 */

export interface SnippetPiece {
  /** The text of the piece (empty for a mention). */
  readonly text: string;
  readonly highlight: boolean;
  /** A complete `<@id>` token: the page shows the person's name. */
  readonly mention?: string;
  /** A complete `<@everyone>` token: the page shows the shared word for everyone. */
  readonly everyone?: true;
}

export interface SnippetRange {
  readonly start: number;
  readonly end: number;
}

/** The longest snippet (K9 box); a shorter one is the whole body, never a window. */
export const SNIPPET_LENGTH = 200;
/** A window may be one or two units shorter: it never splits a surrogate pair at either edge. */
const WINDOW_MIN = SNIPPET_LENGTH - 2;
/** A window starts this many units before its first highlight (K9 box), one later at a pair. */
const LEAD = 40;

// Noncharacters (U+FDD0..U+FDEF) are free for internal use; any in the snippet become U+FFFD.
const OPEN = '\uFDD0';
const CLOSE = '\uFDD1';
/** The last noncharacter of the block (the first is {@link OPEN}). */
const LAST_RESERVED = '\uFDEF';
// Built from the constants: the range has no literal in a character class.
const RESERVED = new RegExp(`[${OPEN}-${LAST_RESERVED}]`, 'g');
const SENTINELS = new RegExp(`[${OPEN}${CLOSE}]`, 'g');
/**
 * An escaped delimiter (`\*`) becomes one of these before parsing, so a delimiter left in the
 * parser's text is known to be the source's own (a cut half) and an escaped one is not.
 */
const ESCAPED: Readonly<Record<string, string>> = {
  '*': '\uFDD2',
  _: '\uFDD3',
  '~': '\uFDD4',
  '`': '\uFDD5',
};
const UNESCAPED: Readonly<Record<string, string>> = Object.fromEntries(
  Object.entries(ESCAPED).map(([char, mark]) => [mark, char]),
);

const MENTION = /<@([\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12})>/g;
/** Any complete mention token, a person's or everyone's. */
const TOKEN = /<@(?:everyone|[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12})>/g;
const UUID_SHAPE = 'xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx';

export function snippetPieces(
  snippet: string,
  highlights: readonly SnippetRange[],
): readonly SnippetPiece[] {
  const text = snippet.replace(RESERVED, '\uFFFD');
  const cut = text.length >= WINDOW_MIN;
  // No highlight, or a first one nearer than LEAD - 1 (the pair rule may move a window's start
  // one unit later), means the window began at the body's start: only its end can be cut.
  const firstHighlight = Math.min(...highlights.map((range) => range.start));
  const cutStart = cut && highlights.length > 0 && firstHighlight >= LEAD - 1;
  // A first highlight further in than LEAD: the window was moved earlier to fill its length (K9
  // box), so it ends at the body's end. At exactly LEAD it may have been (a pair moved its start one
  // later), or the body may go on: read as cut.
  const cutEnd = cut && (highlights.length === 0 || firstHighlight <= LEAD);
  let source = mark(text, wholeTokens(text, highlights));
  if (cut) source = trimCutEdges(source, cutStart);
  const userIds = [...new Set(Array.from(source.matchAll(MENTION), ([, userId]) => userId ?? ''))];
  const units = flatten(parseBody(source, { userIds, everyone: true }));
  return pieces(cut ? dropCutDelimiters(units, cutStart) : units, cutStart, cutEnd);
}

// ---- Before parsing ----------------------------------------------------------------------------

/**
 * The ranges, each widened to the whole of a mention token it starts or ends inside. An escaped
 * token (an odd run of backslashes before its `<`) is text: widening to its `<` would put a
 * boundary between the backslash and the `<`, which switches the escape off.
 */
function wholeTokens(text: string, highlights: readonly SnippetRange[]): readonly SnippetRange[] {
  const tokens = Array.from(text.matchAll(TOKEN))
    .filter(({ index }) => !isEscaped(text, index))
    .map(({ index, 0: token }) => ({ start: index, end: index + token.length }));
  if (tokens.length === 0) return highlights;
  return highlights.map((range) => {
    let { start, end } = range;
    for (const token of tokens) {
      if (start > token.start && start < token.end) start = token.start;
      if (end > token.start && end < token.end) end = token.end;
    }
    return { start, end };
  });
}

/** Whether the character at `index` follows an odd run of backslashes (the parser's escape). */
function isEscaped(text: string, index: number): boolean {
  let backslashes = 0;
  while (text.charAt(index - backslashes - 1) === '\\') backslashes += 1;
  return backslashes % 2 === 1;
}

/** The text with the highlights' boundaries in it, escaped delimiters replaced. */
function mark(text: string, highlights: readonly SnippetRange[]): string {
  const opens = new Set<number>();
  const closes = new Set<number>();
  let last = 0;
  for (const range of [...highlights].sort((a, b) => a.start - b.start)) {
    const start = Math.max(last, wholeChar(text, Math.min(range.start, text.length), -1));
    const end = wholeChar(text, Math.min(range.end, text.length), 1);
    if (end <= start) continue;
    opens.add(start);
    closes.add(end);
    last = end;
  }
  let out = '';
  for (let index = 0; index <= text.length; index += 1) {
    if (closes.has(index)) out += CLOSE;
    if (opens.has(index)) out += OPEN;
    const char = text.charAt(index);
    const next = text.charAt(index + 1);
    const escaped = char === '\\' ? ESCAPED[next] : undefined;
    // A boundary between the backslash and its character leaves the escape as it is.
    const boundaryInside = opens.has(index + 1) || closes.has(index + 1);
    if (char === '\\' && next === '\\' && !boundaryInside) {
      // An escaped backslash: the character after it is not escaped.
      out += '\\\\';
      index += 1;
    } else if (escaped !== undefined && !boundaryInside) {
      out += escaped;
      index += 1;
    } else {
      out += char;
    }
  }
  return out;
}

/** `index` moved off the middle of a surrogate pair (`-1`: before the pair, `1`: after it). */
function wholeChar(text: string, index: number, direction: -1 | 1): number {
  const low = text.charCodeAt(index);
  const high = text.charCodeAt(index - 1);
  const splits = high >= 0xd800 && high <= 0xdbff && low >= 0xdc00 && low <= 0xdfff;
  return splits ? index + (direction === 1 ? 1 : -1) : Math.max(0, index);
}

/** Only the highlight boundaries of `dropped` (they must not get lost with it). */
function keepSentinels(dropped: string): string {
  return Array.from(dropped.matchAll(SENTINELS), ([boundary]) => boundary).join('');
}

/**
 * The halves of a link, an autolink or a mention token a window cut off at its edges: what is
 * shown of them stays (a link's text, an autolink's address), the rest goes.
 */
function trimCutEdges(source: string, cutStart: boolean): string {
  let text = source;
  // At the end: `[text](addr…`, `[text` (the link's text stays), `<https://…` (the address
  // stays, as an autolink shows it), `<@01…` (half a token).
  text = text.replace(
    /(?<!\\)\[([^[\]\n]*)(\]\([^)\n]*)?$/,
    (_, kept: string, tail: string | undefined) => kept + keepSentinels(tail ?? ''),
  );
  text = text.replace(/<((?:https?|mailto):[^\s<>]*)$/i, '$1');
  text = text.replace(/<(?:@[^\s<>]*)?$/, (dropped) => keepSentinels(dropped));
  if (!cutStart) return text;
  // At the start: `text](addr)` (the link's text stays), the rest of an address's path up to its
  // `)` or `>` (a `/` in it: `10:30)` or `3.2)` is text; a tail cut before the path stays, as
  // text, rather than lose a word), the rest of a mention token.
  text = text.replace(
    /^([^[\]\n]*)\](\([^)\s]*\))?/,
    (whole: string, kept: string, tail: string | undefined) =>
      // `text]` alone is a link's text only when a tail follows; else the `]` is the text's own.
      tail === undefined ? whole : kept + keepSentinels(tail),
  );
  text = text.replace(/^[^\s()<>[\]]*\/[^\s()<>[\]]*[)>]/, (dropped) => keepSentinels(dropped));
  text = text.replace(/^([^\s<>]+)>/, (whole: string, rest: string) =>
    isTokenTail(rest.replace(SENTINELS, '')) ? keepSentinels(rest) : whole,
  );
  return text;
}

/** `rest` is how a mention token (`<@id>`, `<@everyone>`) ends before its `>`. */
function isTokenTail(rest: string): boolean {
  if (rest === '') return false;
  if ('@everyone'.endsWith(rest)) return true;
  return /^[\da-f-]+$/.test(rest) && UUID_SHAPE.endsWith(rest.replace(/[\da-f]/g, 'x'));
}

// ---- The parser's nodes as a row of units ------------------------------------------------------

/**
 * One character of what is shown (`text`: the parser's text, where a delimiter is the source's
 * own; `literal`: code, or an escaped character), a mention, a block's line break, or a
 * highlight boundary.
 */
type Unit =
  | { readonly k: 'text' | 'literal'; readonly v: string }
  | { readonly k: 'mention'; readonly userId: string }
  | { readonly k: 'everyone' }
  | { readonly k: 'open' | 'close' };

function flatten(parsed: readonly Block[]): Unit[] {
  const units: Unit[] = [];
  const push = (value: string, kind: 'text' | 'literal'): void => {
    for (const char of value) {
      if (char === OPEN) units.push({ k: 'open' });
      else if (char === CLOSE) units.push({ k: 'close' });
      else {
        const escaped = UNESCAPED[char];
        if (escaped === undefined) units.push({ k: kind, v: char });
        // In code a backslash is text: the escape is shown as it was written.
        else if (kind === 'literal') units.push({ k: 'literal', v: `\\${escaped}` });
        else units.push({ k: 'literal', v: escaped });
      }
    }
  };
  const inline = (nodes: readonly Inline[]): void => {
    for (const node of nodes) {
      switch (node.t) {
        case 'text':
          push(node.v, 'text');
          break;
        case 'code':
          push(node.v, 'literal');
          break;
        case 'br':
          push('\n', 'literal');
          break;
        case 'em':
        case 'strong':
        case 'del':
          inline(node.c);
          break;
        case 'link':
          inline(node.c);
          // The address is not shown; a highlight boundary inside it still counts.
          push(keepSentinels(node.href), 'literal');
          break;
        case 'mention':
          units.push({ k: 'mention', userId: node.userId });
          break;
        case 'everyone':
          units.push({ k: 'everyone' });
          break;
      }
    }
  };
  const blocks = (list: readonly Block[]): void => {
    for (const block of list) {
      switch (block.t) {
        case 'p':
          inline(block.c);
          break;
        case 'pre':
          push(block.v, 'literal');
          break;
        case 'quote':
          blocks(block.c);
          break;
        case 'list':
          for (const item of block.items) {
            blocks(item);
            push('\n', 'literal');
          }
          break;
      }
      push('\n', 'literal');
    }
  };
  blocks(parsed);
  return units;
}

// ---- Delimiters the window cut in half ---------------------------------------------------------

function charOf(unit: Unit | undefined): string {
  if (unit === undefined) return '';
  if (unit.k === 'mention' || unit.k === 'everyone') return 'a';
  return 'v' in unit ? unit.v : '';
}

/**
 * The emphasis, strike-through and code delimiters the parser left that are a cut mark's half: at
 * the start (when it can be cut) one that touches it or could only close, at the end one that
 * touches it or could only open.
 */
function dropCutDelimiters(units: readonly Unit[], cutStart: boolean): Unit[] {
  const shown = units.filter((unit) => unit.k !== 'open' && unit.k !== 'close');
  const drop = new Set<Unit>();
  let index = 0;
  while (index < shown.length) {
    const unit = shown[index];
    const char = unit?.k === 'text' ? unit.v : '';
    if (!'*_~`'.includes(char) || char === '') {
      index += 1;
      continue;
    }
    let end = index + 1;
    while (end < shown.length && shown[end]?.k === 'text' && charOf(shown[end]) === char) end += 1;
    const length = end - index;
    const before = charOf(shown[index - 1]);
    const after = charOf(shown[end]);
    let cutHalf: boolean;
    if (char === '`') cutHalf = true;
    else if (char === '~' && length !== 2) cutHalf = false;
    else {
      const { leftFlanking, rightFlanking } = flanking(before, after);
      const startHalf = !hasText(shown, index, -1) || (rightFlanking && !leftFlanking);
      const endHalf = !hasText(shown, end - 1, 1) || (leftFlanking && !rightFlanking);
      cutHalf = (cutStart && startHalf) || endHalf;
    }
    if (cutHalf) for (const run of shown.slice(index, end)) drop.add(run);
    index = end;
  }
  return units.filter((unit) => !drop.has(unit));
}

/** Whether something other than white space is shown before (`-1`) or after (`1`) `index`. */
function hasText(shown: readonly Unit[], index: number, direction: -1 | 1): boolean {
  for (let at = index + direction; at >= 0 && at < shown.length; at += direction)
    if (charOf(shown[at]).trim() !== '') return true;
  return false;
}

// ---- Pieces --------------------------------------------------------------------------------------

function pieces(
  units: readonly Unit[],
  cutStart: boolean,
  cutEnd: boolean,
): readonly SnippetPiece[] {
  const out: Piece[] = [];
  let highlight = false;
  for (const unit of units) {
    switch (unit.k) {
      case 'open':
      case 'close':
        highlight = unit.k === 'open';
        break;
      case 'mention':
        out.push({ text: '', highlight, mention: unit.userId });
        break;
      case 'everyone':
        out.push({ text: '', highlight, everyone: true });
        break;
      case 'text':
      case 'literal': {
        const last = out.at(-1);
        if (last !== undefined && !isToken(last) && last.highlight === highlight)
          last.text += unit.v;
        else out.push({ text: unit.v, highlight });
        break;
      }
    }
  }
  // Blocks are lines; blank lines and the white space around the whole go.
  for (const piece of out) piece.text = piece.text.replace(/\n\s*\n/g, '\n');
  trimEdge(out, 0, 1);
  trimEdge(out, out.length - 1, -1);
  const kept = out.filter((piece) => isToken(piece) || piece.text !== '');
  // A cut window starts and ends at a word, with "…" at the cut end (P20 (gb); client side only).
  if (cutStart) wordStart(kept);
  if (cutEnd) wordEnd(kept);
  return kept;
}

const ELLIPSIS = '…';

interface Piece {
  text: string;
  highlight: boolean;
  mention?: string;
  everyone?: true;
}

/** A piece that stands for a mention token (a person's or everyone's), not for text. */
function isToken(piece: { readonly mention?: string; readonly everyone?: true }): boolean {
  return piece.mention !== undefined || piece.everyone === true;
}

/**
 * A window cut before its start: the word it cut in half goes (the characters before the first
 * white space, when they are plain text: never a highlight or a mention, and never the whole
 * first piece when a highlight follows it), and "…" stands in front.
 */
function wordStart(out: Piece[]): void {
  const first = out.at(0);
  if (first === undefined) return;
  if (!isToken(first) && !first.highlight) {
    // The edges are trimmed already: white space is never at 0.
    const space = first.text.search(/\s/u);
    if (space > 0 || out.length === 1)
      first.text = space < 0 ? '' : first.text.slice(space).trimStart();
  }
  if (!isToken(first) && !first.highlight && first.text !== '') first.text = ELLIPSIS + first.text;
  else out.unshift({ text: ELLIPSIS, highlight: false });
  if (first.text === '') out.splice(out.indexOf(first), 1);
}

/** A window cut before its end: likewise its last word goes, and "…" follows. */
function wordEnd(out: Piece[]): void {
  const last = out.at(-1);
  if (last === undefined) return;
  if (!isToken(last) && !last.highlight) {
    // A piece after a highlight may start with the white space that ends the highlighted word.
    const match = /\s\S*$/u.exec(last.text);
    if (match !== null || out.length === 1)
      last.text = match === null ? '' : last.text.slice(0, match.index).trimEnd();
  }
  if (!isToken(last) && !last.highlight && last.text !== '') last.text += ELLIPSIS;
  else out.push({ text: ELLIPSIS, highlight: false });
  if (last.text === '') out.splice(out.indexOf(last), 1);
}

function trimEdge(out: Piece[], from: number, step: 1 | -1): void {
  for (let index = from; index >= 0 && index < out.length; index += step) {
    const piece = out[index];
    if (piece === undefined || isToken(piece)) return;
    piece.text = step === 1 ? piece.text.trimStart() : piece.text.trimEnd();
    if (piece.text !== '') return;
  }
}
