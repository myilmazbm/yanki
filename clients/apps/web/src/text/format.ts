/**
 * The message body format of K12 (docs/protocol.md "Mesaj gövdesinin biçimi (K12)"), parsed into
 * plain data nodes: the app's one parser of it (P20 (bl)). Nothing here produces HTML: the
 * timeline's `Body.tsx` (and the thread panel's) turns the nodes into React elements, so every
 * character of a body reaches the DOM as text (T13); `plainText.ts` derives the one-line form of
 * the conversation list and the notification from the same nodes.
 *
 * The meaning is CommonMark 0.31.2 restricted to the open structures: emphasis, strong, GFM
 * strikethrough (`~~x~~`), inline code, fenced code blocks, inline links `[text](dest)`, `<https://…>`
 * autolinks and bare `http(s)://` addresses, bullet and ordered lists, block quotes and backslash
 * escapes. Every other structure (headings, thematic breaks, tables, images, raw HTML, reference
 * links, indented code, entities, e-mail and non-http autolinks) stays its source text. Every line
 * break inside a paragraph is a hard break. A link whose destination's scheme is not `http`,
 * `https` or `mailto` is not built: its text is shown. A mention token is a mention only when the
 * message's typed list names it (`<@id>` in `userIds`, `<@everyone>` with `everyone`).
 */

export type Inline =
  | { readonly t: 'text'; readonly v: string }
  | { readonly t: 'br' }
  | { readonly t: 'code'; readonly v: string }
  | { readonly t: 'em' | 'strong' | 'del'; readonly c: readonly Inline[] }
  | { readonly t: 'link'; readonly href: string; readonly c: readonly Inline[] }
  | { readonly t: 'mention'; readonly userId: string }
  | { readonly t: 'everyone' };

export type Block =
  | { readonly t: 'p'; readonly c: readonly Inline[] }
  | { readonly t: 'pre'; readonly v: string; readonly lang?: string }
  | { readonly t: 'quote'; readonly c: readonly Block[] }
  | {
      readonly t: 'list';
      readonly ordered: boolean;
      readonly start: number;
      readonly items: readonly (readonly Block[])[];
    };

/** The typed mention list of a message (`StoredMessage.mentions`). */
export interface MentionList {
  readonly userIds?: readonly string[];
  readonly everyone?: boolean;
}

/** Parses a message body. Total: every input gives a result, nothing throws. */
export function parseBody(body: string, mentions?: MentionList): readonly Block[] {
  const lines = body.replace(/\r\n?/g, '\n').split('\n');
  const allowed: Mentions = {
    users: new Set(mentions?.userIds ?? []),
    everyone: mentions?.everyone === true,
  };
  return parseBlocks(lines, allowed, 0);
}

/** Schemes a link may carry (case-insensitive). */
const LINK_SCHEME = /^(?:https?|mailto):/i;

/** Whether `href` may be drawn as a link: an allowed scheme, nothing the URL parser rewrites. */
export function isAllowedHref(href: string): boolean {
  // No whitespace or control characters: browsers strip some of them while parsing a URL, which
  // could hide a scheme from the check below.
  if (!LINK_SCHEME.test(href) || /[\s\p{Cc}]/u.test(href)) return false;
  try {
    const protocol = new URL(href).protocol;
    return protocol === 'http:' || protocol === 'https:' || protocol === 'mailto:';
  } catch {
    return false;
  }
}

interface Mentions {
  readonly users: ReadonlySet<string>;
  readonly everyone: boolean;
}

// ---- Blocks ------------------------------------------------------------------------------

/** Nesting limit of quotes and lists: deeper markers are text (a hostile body cannot recurse). */
const MAX_DEPTH = 16;

const FENCE = /^( {0,3})(`{3,}|~{3,})(.*)$/;
const QUOTE = /^ {0,3}>/;
const LIST_ITEM = /^( {0,3})([-+*]|\d{1,9}[.)])(?:([ \t]+)(.*))?$/;
const THEMATIC = /^ {0,3}([-*_])(?:[ \t]*\1){2,}[ \t]*$/;

function isBlank(line: string): boolean {
  return /^[ \t]*$/.test(line);
}

function indentOf(line: string): number {
  let width = 0;
  for (const char of line) {
    if (char === ' ') width += 1;
    else if (char === '\t') width += 4 - (width % 4);
    else break;
  }
  return width;
}

/** Removes `count` columns of leading indentation (spaces; a tab counts to the next stop of 4). */
function stripIndent(line: string, count: number): string {
  let width = 0;
  let index = 0;
  while (index < line.length && width < count) {
    const char = line.charAt(index);
    if (char === ' ') width += 1;
    else if (char === '\t') width += 4 - (width % 4);
    else break;
    index += 1;
  }
  return (width > count ? ' '.repeat(width - count) : '') + line.slice(index);
}

interface Fence {
  readonly indent: number;
  readonly char: string;
  readonly length: number;
  readonly lang: string | undefined;
}

function matchFence(line: string): Fence | undefined {
  const match = FENCE.exec(line);
  if (match === null) return undefined;
  const [, indent = '', run = '', info = ''] = match;
  const char = run.charAt(0);
  // A backtick fence's info string has no backtick (it would be inline code instead).
  if (char === '`' && info.includes('`')) return undefined;
  const lang = info.trim().split(/\s+/).at(0);
  return { indent: indent.length, char, length: run.length, lang: lang === '' ? undefined : lang };
}

function closesFence(line: string, fence: Fence): boolean {
  const match = /^ {0,3}(`+|~+)[ \t]*$/.exec(line);
  const run = match?.at(1);
  return run?.startsWith(fence.char) === true && run.length >= fence.length;
}

interface ListMarker {
  readonly ordered: boolean;
  /** `-`, `+`, `*`, `.` or `)`: items of one list share it. */
  readonly delimiter: string;
  readonly start: number;
  /** Columns from the line start to the item's content. */
  readonly contentIndent: number;
  readonly first: string;
  readonly empty: boolean;
}

function matchListItem(line: string): ListMarker | undefined {
  if (THEMATIC.test(line)) return undefined;
  const match = LIST_ITEM.exec(line);
  if (match === null) return undefined;
  const [, indent = '', marker = '', spaces, rest = ''] = match;
  const ordered = /\d/.test(marker.charAt(0));
  const empty = spaces === undefined || isBlank(rest);
  const gap = spaces === undefined ? 1 : indentOf(spaces);
  // Five or more spaces after the marker: the content starts after one (the rest is text).
  const contentGap = empty || gap > 4 ? 1 : gap;
  const markerWidth = indent.length + marker.length;
  const first = spaces === undefined ? '' : gap > 4 ? ' '.repeat(gap - 1) + rest : rest;
  return {
    ordered,
    delimiter: ordered ? marker.slice(-1) : marker,
    start: ordered ? Number.parseInt(marker.slice(0, -1), 10) : 1,
    contentIndent: markerWidth + contentGap,
    first,
    empty,
  };
}

/** Whether `line` starts a block that ends a paragraph (lazy continuation stops there). */
function interrupts(line: string): boolean {
  if (matchFence(line) !== undefined || QUOTE.test(line)) return true;
  const item = matchListItem(line);
  // An ordered item interrupts a paragraph only when it starts at 1, and no empty item does.
  return item !== undefined && !item.empty && (!item.ordered || item.start === 1);
}

function parseBlocks(lines: readonly string[], mentions: Mentions, depth: number): Block[] {
  const blocks: Block[] = [];
  let paragraph: string[] | null = null;
  const flush = (): void => {
    if (paragraph === null) return;
    blocks.push({ t: 'p', c: parseInline(paragraph.join('\n'), mentions) });
    paragraph = null;
  };
  let index = 0;
  while (index < lines.length) {
    const line = lines[index] ?? '';
    if (isBlank(line)) {
      flush();
      index += 1;
      continue;
    }
    const fence = matchFence(line);
    if (fence !== undefined) {
      flush();
      const content: string[] = [];
      index += 1;
      while (index < lines.length) {
        const inner = lines[index] ?? '';
        index += 1;
        if (closesFence(inner, fence)) break;
        content.push(stripIndent(inner, fence.indent));
      }
      blocks.push({
        t: 'pre',
        v: content.join('\n'),
        ...(fence.lang === undefined ? {} : { lang: fence.lang }),
      });
      continue;
    }
    if (depth < MAX_DEPTH && QUOTE.test(line)) {
      flush();
      const inner: string[] = [];
      let open = false;
      while (index < lines.length) {
        const current = lines[index] ?? '';
        if (QUOTE.test(current)) {
          const stripped = current.replace(/^ {0,3}>[ \t]?/, '');
          inner.push(stripped);
          open = !isBlank(stripped) && matchFence(stripped) === undefined;
        } else if (open && !isBlank(current) && !interrupts(current)) {
          // Lazy continuation of the quote's paragraph.
          inner.push(current);
        } else {
          break;
        }
        index += 1;
      }
      blocks.push({ t: 'quote', c: parseBlocks(inner, mentions, depth + 1) });
      continue;
    }
    const marker = depth < MAX_DEPTH ? matchListItem(line) : undefined;
    if (
      marker !== undefined &&
      (paragraph === null || (!marker.empty && (!marker.ordered || marker.start === 1)))
    ) {
      flush();
      index = parseList(lines, index, marker, mentions, depth, blocks);
      continue;
    }
    if (paragraph === null && indentOf(line) >= 4) {
      // An indented code block is closed: its lines are text, indentation included.
      const text: string[] = [];
      while (index < lines.length) {
        const current = lines[index] ?? '';
        if (!isBlank(current) && indentOf(current) < 4) break;
        text.push(current);
        index += 1;
      }
      while (text.length > 0 && isBlank(text.at(-1) ?? '')) text.pop();
      blocks.push({ t: 'p', c: parseInline(text.join('\n'), mentions) });
      continue;
    }
    paragraph ??= [];
    paragraph.push(line.replace(/^[ \t]+/, ''));
    index += 1;
  }
  flush();
  return blocks;
}

/** Parses one list starting at `start`; returns the index of the first line after it. */
function parseList(
  lines: readonly string[],
  start: number,
  first: ListMarker,
  mentions: Mentions,
  depth: number,
  blocks: Block[],
): number {
  const items: string[][] = [];
  let item: string[] = [first.first];
  let marker = first;
  let index = start + 1;
  let lastBlank = first.empty;
  let paragraphOpen = !first.empty;
  while (index < lines.length) {
    const line = lines[index] ?? '';
    if (isBlank(line)) {
      // An item that starts empty ends at a blank line before any content.
      if (item.length === 1 && marker.empty) break;
      item.push('');
      lastBlank = true;
      paragraphOpen = false;
      index += 1;
      continue;
    }
    if (indentOf(line) >= marker.contentIndent) {
      item.push(stripIndent(line, marker.contentIndent));
      lastBlank = false;
      paragraphOpen = true;
      index += 1;
      continue;
    }
    const next = matchListItem(line);
    if (next?.ordered === first.ordered && next.delimiter === first.delimiter) {
      items.push(item);
      item = [next.first];
      marker = next;
      lastBlank = next.empty;
      paragraphOpen = !next.empty;
      index += 1;
      continue;
    }
    if (paragraphOpen && !lastBlank && !interrupts(line) && next === undefined) {
      // Lazy continuation of the item's paragraph.
      item.push(line);
      index += 1;
      continue;
    }
    break;
  }
  items.push(item);
  blocks.push({
    t: 'list',
    ordered: first.ordered,
    start: first.start,
    items: items.map((lines) => parseBlocks(lines, mentions, depth + 1)),
  });
  return index;
}

// ---- Inlines -----------------------------------------------------------------------------

/** A text node that may open or close emphasis (`*`, `_` runs, `~~`). */
interface Delimiter {
  readonly node: MutableText;
  readonly char: string;
  readonly length: number;
  count: number;
  readonly canOpen: boolean;
  readonly canClose: boolean;
}

interface MutableText {
  t: 'text';
  v: string;
}

interface Wrapper {
  readonly t: 'em' | 'strong' | 'del';
  readonly c: Item[];
}

interface LinkItem {
  readonly t: 'link';
  /** `undefined`: link syntax whose scheme is not allowed; only its text is drawn. */
  readonly href: string | undefined;
  readonly c: Item[];
}

type Item =
  | MutableText
  | Wrapper
  | LinkItem
  | Exclude<Inline, { t: 'text' | 'em' | 'strong' | 'del' | 'link' }>;

interface Bracket {
  readonly node: MutableText;
  readonly image: boolean;
  /** Source position of `[` (or `!` of `![`). */
  readonly source: number;
  /** Delimiters before the bracket (`delimiters.length` when it was pushed). */
  readonly bottom: number;
  active: boolean;
}

const ESCAPABLE = /[!-/:-@[-`{-~]/;
const PUNCTUATION = /[\p{P}\p{S}]/u;
const WHITESPACE = /\s/u;
const MENTION = /^<@(?:([\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12})|everyone)>/;
const AUTOLINK = /^<([A-Za-z][A-Za-z\d+.-]{1,31}):([^\s<>\p{Cc}]*)>/u;
const EMAIL_AUTOLINK =
  /^<[A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z\d](?:[A-Za-z\d-]{0,61}[A-Za-z\d])?(?:\.[A-Za-z\d](?:[A-Za-z\d-]{0,61}[A-Za-z\d])?)*>/;
const HTML_TAG =
  /^(?:<[A-Za-z][A-Za-z\d-]*(?:\s+[A-Za-z_:][\w.:-]*(?:\s*=\s*(?:[^\s"'=<>`]+|'[^']*'|"[^"]*"))?)*\s*\/?>|<\/[A-Za-z][A-Za-z\d-]*\s*>|<!--[\s\S]*?-->|<\?[\s\S]*?\?>|<![A-Za-z][^>]*>|<!\[CDATA\[[\s\S]*?\]\]>)/;
const BARE_URL = /^https?:\/\/[\w-]+(?:\.[\w-]+)+[^\s<]*/i;
const SPECIAL = /[\\`<*_~![\]\n]|https?:\/\//i;

function isPunctuation(char: string): boolean {
  return char !== '' && PUNCTUATION.test(char);
}

function isSpace(char: string): boolean {
  return char === '' || WHITESPACE.test(char);
}

/**
 * CommonMark's flanking of a delimiter run between the characters `before` and `after` (`''` at
 * an edge): left-flanking may open emphasis, right-flanking may close it. Exported for the search
 * snippet, which drops the half of a mark its window cut off by the same rule.
 */
export function flanking(
  before: string,
  after: string,
): { readonly leftFlanking: boolean; readonly rightFlanking: boolean } {
  return {
    leftFlanking:
      !isSpace(after) && (!isPunctuation(after) || isSpace(before) || isPunctuation(before)),
    rightFlanking:
      !isSpace(before) && (!isPunctuation(before) || isSpace(after) || isPunctuation(after)),
  };
}

/** The code point before `index` (an astral emoji is one character). */
function charBefore(text: string, index: number): string {
  if (index <= 0) return '';
  const low = text.charCodeAt(index - 1);
  if (low >= 0xdc00 && low <= 0xdfff && index >= 2) return text.slice(index - 2, index);
  return text.charAt(index - 1);
}

function charAt(text: string, index: number): string {
  const code = text.codePointAt(index);
  return code === undefined ? '' : String.fromCodePoint(code);
}

function parseInline(text: string, mentions: Mentions): Inline[] {
  const items: Item[] = [];
  const delimiters: Delimiter[] = [];
  const brackets: Bracket[] = [];
  const pushText = (value: string): MutableText => {
    const node: MutableText = { t: 'text', v: value };
    items.push(node);
    return node;
  };
  let index = 0;
  while (index < text.length) {
    const char = text.charAt(index);
    switch (char) {
      case '\\': {
        const next = text.charAt(index + 1);
        if (next === '\n') {
          items.push({ t: 'br' });
          index += 2;
        } else if (next !== '' && ESCAPABLE.test(next)) {
          pushText(next);
          index += 2;
        } else {
          pushText('\\');
          index += 1;
        }
        continue;
      }
      case '\n':
        items.push({ t: 'br' });
        index += 1;
        continue;
      case '`': {
        const run = /^`+/.exec(text.slice(index))?.at(0) ?? '`';
        const close = findClosingBackticks(text, index + run.length, run.length);
        if (close < 0) {
          pushText(run);
          index += run.length;
          continue;
        }
        let code = text.slice(index + run.length, close).replaceAll('\n', ' ');
        if (code.length >= 2 && code.startsWith(' ') && code.endsWith(' ') && code.trim() !== '')
          code = code.slice(1, -1);
        items.push({ t: 'code', v: code });
        index = close + run.length;
        continue;
      }
      case '<': {
        const rest = text.slice(index);
        const mention = MENTION.exec(rest);
        if (mention !== null) {
          const [token, userId] = mention;
          if (userId === undefined) {
            if (mentions.everyone) items.push({ t: 'everyone' });
            else pushText(token);
          } else if (mentions.users.has(userId)) {
            items.push({ t: 'mention', userId });
          } else {
            pushText(token);
          }
          index += token.length;
          continue;
        }
        const autolink = AUTOLINK.exec(rest);
        if (autolink !== null) {
          const [whole, scheme = ''] = autolink;
          const uri = whole.slice(1, -1);
          // eslint-disable-next-line no-restricted-syntax -- URI schemes are ASCII protocol tokens
          const lower = scheme.toLowerCase();
          if ((lower === 'http' || lower === 'https') && isAllowedHref(uri))
            items.push({ t: 'link', href: uri, c: [{ t: 'text', v: uri }] });
          else pushText(whole);
          index += whole.length;
          continue;
        }
        const closed = EMAIL_AUTOLINK.exec(rest) ?? HTML_TAG.exec(rest);
        if (closed !== null) {
          // Closed structures (e-mail autolinks, raw HTML) are their source text.
          const [source] = closed;
          pushText(source);
          index += source.length;
          continue;
        }
        pushText('<');
        index += 1;
        continue;
      }
      case '*':
      case '_':
      case '~': {
        const run = new RegExp(`^\\${char}+`).exec(text.slice(index))?.at(0) ?? char;
        const before = charBefore(text, index);
        const after = charAt(text, index + run.length);
        const { leftFlanking, rightFlanking } = flanking(before, after);
        const node = pushText(run);
        index += run.length;
        if (char === '~') {
          if (run.length === 2)
            delimiters.push({
              node,
              char,
              length: 2,
              count: 2,
              canOpen: leftFlanking,
              canClose: rightFlanking,
            });
          continue;
        }
        const canOpen =
          char === '*' ? leftFlanking : leftFlanking && (!rightFlanking || isPunctuation(before));
        const canClose =
          char === '*' ? rightFlanking : rightFlanking && (!leftFlanking || isPunctuation(after));
        if (canOpen || canClose)
          delimiters.push({ node, char, length: run.length, count: run.length, canOpen, canClose });
        continue;
      }
      case '!':
        if (text.charAt(index + 1) === '[') {
          brackets.push({
            node: pushText('!['),
            image: true,
            source: index,
            bottom: delimiters.length,
            active: true,
          });
          index += 2;
        } else {
          pushText('!');
          index += 1;
        }
        continue;
      case '[':
        brackets.push({
          node: pushText('['),
          image: false,
          source: index,
          bottom: delimiters.length,
          active: true,
        });
        index += 1;
        continue;
      case ']': {
        const opener = brackets.pop();
        if (opener?.active !== true) {
          pushText(']');
          index += 1;
          continue;
        }
        const link = parseLinkTail(text, index + 1);
        if (link === undefined) {
          pushText(']');
          index += 1;
          continue;
        }
        const at = items.indexOf(opener.node);
        if (opener.image) {
          // Images are closed: the whole `![alt](dest)` is its source text.
          items.splice(at);
          delimiters.splice(opener.bottom);
          pushText(text.slice(opener.source, link.end));
        } else {
          processEmphasis(items, delimiters, opener.bottom);
          const children = items.splice(at + 1);
          items.splice(at, 1);
          items.push({ t: 'link', href: link.href, c: children });
          // No link inside a link: earlier openers can no longer form one.
          for (const bracket of brackets) if (!bracket.image) bracket.active = false;
        }
        index = link.end;
        continue;
      }
      default:
        break;
    }
    if ((char === 'h' || char === 'H') && startsBareUrl(text, index)) {
      const url = bareUrl(text.slice(index));
      if (url !== undefined) {
        items.push({ t: 'link', href: url, c: [{ t: 'text', v: url }] });
        index += url.length;
        continue;
      }
    }
    // Plain text up to the next character that may start something.
    const rest = text.slice(index + 1);
    const next = SPECIAL.exec(rest);
    const end = next === null ? text.length : index + 1 + next.index;
    pushText(text.slice(index, end));
    index = end;
  }
  processEmphasis(items, delimiters, 0);
  return finish(items);
}

function findClosingBackticks(text: string, from: number, length: number): number {
  let index = from;
  while (index < text.length) {
    const found = text.indexOf('`', index);
    if (found < 0) return -1;
    let end = found;
    while (text.charAt(end) === '`') end += 1;
    if (end - found === length) return found;
    index = end;
  }
  return -1;
}

function startsBareUrl(text: string, index: number): boolean {
  const before = charBefore(text, index);
  return before === '' || isSpace(before) || '*_~('.includes(before);
}

/** A GFM extended `http(s)://` autolink at the start of `rest`, with trailing punctuation cut. */
function bareUrl(rest: string): string | undefined {
  const match = BARE_URL.exec(rest);
  if (match === null) return undefined;
  let [url] = match;
  for (;;) {
    const last = url.charAt(url.length - 1);
    if ('?!.,:*_~\'"'.includes(last)) {
      url = url.slice(0, -1);
      continue;
    }
    if (last === ')') {
      const open = url.split('(').length - 1;
      const close = url.split(')').length - 1;
      if (close > open) {
        url = url.slice(0, -1);
        continue;
      }
    }
    if (last === ';') {
      const entity = /&[A-Za-z\d]+;$/.exec(url);
      if (entity !== null) {
        url = url.slice(0, entity.index);
        continue;
      }
    }
    break;
  }
  const domain = /^https?:\/\/([^/?#]*)/i.exec(url)?.at(1) ?? '';
  const segments = domain.split('.');
  // GFM: no underscore in the last two segments of the domain.
  if (segments.length < 2 || segments.slice(-2).some((segment) => segment.includes('_')))
    return undefined;
  return isAllowedHref(url) ? url : undefined;
}

interface LinkTail {
  /** `undefined`: link syntax, but its scheme is not allowed (the text is shown). */
  readonly href: string | undefined;
  /** Index after the closing `)`. */
  readonly end: number;
}

/** `(dest "title")` right after `]`, as CommonMark's inline link; `undefined` when it is not one. */
function parseLinkTail(text: string, start: number): LinkTail | undefined {
  if (text.charAt(start) !== '(') return undefined;
  let index = skipSpace(text, start + 1);
  let destination = '';
  if (text.charAt(index) === '<') {
    index += 1;
    for (;;) {
      const char = text.charAt(index);
      if (char === '' || char === '\n' || char === '<') return undefined;
      if (char === '>') {
        index += 1;
        break;
      }
      if (char === '\\' && ESCAPABLE.test(text.charAt(index + 1))) {
        destination += text.charAt(index + 1);
        index += 2;
        continue;
      }
      destination += char;
      index += 1;
    }
  } else {
    let depth = 0;
    for (;;) {
      const char = text.charAt(index);
      if (char === '' || /[\s\p{Cc}]/u.test(char)) break;
      if (char === '\\' && ESCAPABLE.test(text.charAt(index + 1))) {
        destination += text.charAt(index + 1);
        index += 2;
        continue;
      }
      if (char === '(') depth += 1;
      if (char === ')') {
        if (depth === 0) break;
        depth -= 1;
      }
      destination += char;
      index += 1;
    }
    if (depth !== 0) return undefined;
  }
  const afterDestination = index;
  index = skipSpace(text, index);
  if (index > afterDestination) {
    // A title (parsed, never drawn).
    const open = text.charAt(index);
    const close = open === '"' ? '"' : open === "'" ? "'" : open === '(' ? ')' : '';
    if (close !== '') {
      index += 1;
      for (;;) {
        const char = text.charAt(index);
        if (char === '') return undefined;
        if (char === '\\') {
          index += 2;
          continue;
        }
        if (char === close) {
          index += 1;
          break;
        }
        if (open === '(' && char === '(') return undefined;
        index += 1;
      }
      index = skipSpace(text, index);
    }
  }
  if (text.charAt(index) !== ')') return undefined;
  return { href: isAllowedHref(destination) ? destination : undefined, end: index + 1 };
}

/** Skips spaces, tabs and at most one line break. */
function skipSpace(text: string, start: number): number {
  let index = start;
  let newlines = 0;
  for (;;) {
    const char = text.charAt(index);
    if (char === ' ' || char === '\t') index += 1;
    else if (char === '\n' && newlines === 0) {
      newlines += 1;
      index += 1;
    } else return index;
  }
}

/** CommonMark's "process emphasis" over the delimiters above `bottom` (GFM `~~` included). */
function processEmphasis(items: Item[], delimiters: Delimiter[], bottom: number): void {
  const openersBottom = new Map<string, number>();
  let current = bottom;
  while (current < delimiters.length) {
    const closer = delimiters[current];
    if (closer === undefined) break;
    if (!closer.canClose) {
      current += 1;
      continue;
    }
    const key = `${closer.char}${String(closer.canOpen)}${String(closer.length % 3)}`;
    const floor = Math.max(bottom, openersBottom.get(key) ?? bottom);
    let openerIndex = -1;
    for (let candidate = current - 1; candidate >= floor; candidate -= 1) {
      const opener = delimiters[candidate];
      if (opener?.char !== closer.char || !opener.canOpen) continue;
      if (
        closer.char !== '~' &&
        (opener.canClose || closer.canOpen) &&
        (opener.length + closer.length) % 3 === 0 &&
        !(opener.length % 3 === 0 && closer.length % 3 === 0)
      )
        continue;
      openerIndex = candidate;
      break;
    }
    if (openerIndex < 0) {
      openersBottom.set(key, current);
      if (!closer.canOpen) delimiters.splice(current, 1);
      else current += 1;
      continue;
    }
    const opener = delimiters[openerIndex];
    if (opener === undefined) break;
    const used = closer.char === '~' ? 2 : opener.count >= 2 && closer.count >= 2 ? 2 : 1;
    opener.count -= used;
    closer.count -= used;
    opener.node.v = opener.node.v.slice(0, opener.count);
    closer.node.v = closer.node.v.slice(0, closer.count);
    const from = items.indexOf(opener.node);
    const to = items.indexOf(closer.node);
    const children = items.slice(from + 1, to);
    items.splice(from + 1, to - from - 1, {
      t: closer.char === '~' ? 'del' : used === 2 ? 'strong' : 'em',
      c: children,
    });
    delimiters.splice(openerIndex + 1, current - openerIndex - 1);
    current = openerIndex + 1;
    if (opener.count === 0) {
      items.splice(items.indexOf(opener.node), 1);
      delimiters.splice(openerIndex, 1);
      current -= 1;
    }
    if (closer.count === 0) {
      items.splice(items.indexOf(closer.node), 1);
      delimiters.splice(current, 1);
    }
  }
  delimiters.splice(bottom);
}

/** Turns items into nodes: empty texts dropped, neighbouring texts joined, links checked. */
function finish(items: readonly Item[]): Inline[] {
  const out: Inline[] = [];
  for (const item of items) {
    if (item.t === 'text') {
      if (item.v === '') continue;
      const last = out.at(-1);
      if (last?.t === 'text') out[out.length - 1] = { t: 'text', v: last.v + item.v };
      else out.push({ t: 'text', v: item.v });
    } else if ('c' in item && item.t !== 'link') {
      out.push({ t: item.t, c: finish(item.c) });
    } else if (item.t === 'link') {
      const children = finish(item.c);
      // A destination whose scheme is not allowed: the link's text, without a link.
      if (item.href === undefined) for (const child of children) pushMerged(out, child);
      else out.push({ t: 'link', href: item.href, c: children });
    } else {
      out.push(item);
    }
  }
  return out;
}

function pushMerged(out: Inline[], node: Inline): void {
  const last = out.at(-1);
  if (node.t === 'text' && last?.t === 'text')
    out[out.length - 1] = { t: 'text', v: last.v + node.v };
  else out.push(node);
}
