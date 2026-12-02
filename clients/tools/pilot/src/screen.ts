// How `look` cuts a screen whose accessibility tree is longer than its answer may be (P20 (gy) 6).
// The tree is the page's ARIA snapshot (YAML-like: `- role "name":` lines, children indented by
// two spaces). It is split into the screen's parts, each landmark a person looks at for itself: a
// dialog, the main pane, the section's list pane beside it (the activity list, the team tree, the
// settings list), the side panel (the thread), then the banner, the navigation rail and the chat
// list, which go first. A short banner or top-level line (the app's connection state, its prompt
// to reload) is kept whole before that. The kept parts share the limit; a part too long for its
// share is cut at its end, never dropped, and the answer says which parts were cut and by how
// much. Nothing here touches a page.

/** What a part of the screen is, in the order in which it is kept. */
export type PartKind = 'dialog' | 'main' | 'pane' | 'aside' | 'banner' | 'other' | 'rail' | 'chats';

/** The parts a person looks at: they share the limit before anything else gets a character. */
const KEPT: readonly PartKind[] = ['dialog', 'main', 'pane', 'aside'];
/** The rest, given what the kept parts leave, in this order. */
const SPARE: readonly PartKind[] = ['banner', 'other', 'rail', 'chats'];
/** A banner or other top-level part this short is kept whole before the kept parts share. */
const SMALL_PART = 300;

interface Part {
  readonly kind: PartKind;
  /** The part's role and name as the tree gives them (`region "Etkinlik"`). */
  readonly label: string;
  /** Its line numbers in the tree, in order (a dialog or a panel inside it is a part of its own). */
  readonly lines: number[];
  /** Its length in characters, line breaks included. */
  readonly size: number;
}

export interface CutScreen {
  /** The tree as the answer prints it, at most `limit` characters. */
  readonly text: string;
  /** Whether anything was cut. */
  readonly cut: boolean;
}

// A line whose name holds a colon is written in single quotes as a whole (`- 'link "a: b"':`).
const NODE = /^(\s*)- '?([a-z]+)(?:\s+("(?:[^"\\]|\\.)*"|'(?:[^']|'')*'))?/;

function indent(line: string): number {
  return line.length - line.trimStart().length;
}

/** A tree line that opens a node (`- role ...`), with its depth, role and quoted name. */
function node(line: string): { depth: number; role: string; name: string } | null {
  const match = NODE.exec(line);
  if (match === null) return null;
  return { depth: match[1]?.length ?? 0, role: match[2] ?? '', name: match[3] ?? '' };
}

/** The name as written, without its quotes (`"Etkinlik"` → Etkinlik). */
function unquote(name: string): string {
  if (name.startsWith('"')) return name.slice(1, -1).replace(/\\(.)/g, '$1');
  if (name.startsWith("'")) return name.slice(1, -1).replaceAll("''", "'");
  return name;
}

function clip(text: string, max: number): string {
  return text.length <= max ? text : `${text.slice(0, max - 1)}…`;
}

/** The end (exclusive) of the node that starts at `start`: the next line at its depth or above. */
function subtreeEnd(lines: readonly string[], start: number): number {
  const depth = indent(lines[start] ?? '');
  let end = start + 1;
  while (end < lines.length) {
    const line = lines[end] ?? '';
    if (line.trim() !== '' && indent(line) <= depth && line.trimStart().startsWith('- ')) break;
    end += 1;
  }
  return end;
}

/**
 * The parts of the screen. Each top-level node is one part; a dialog or a side panel anywhere
 * inside another part is carved out as a part of its own (the thread panel lives inside `main`).
 */
export function screenParts(tree: string, chatListNames: readonly string[]): Part[] {
  const lines = tree.split('\n');
  const owner = new Array<number>(lines.length).fill(-1);
  const found: { kind: PartKind; label: string }[] = [];
  const chats = new Set(chatListNames.map((name) => name.trim().toLocaleLowerCase('tr-TR')));
  const kindOf = (role: string, name: string, top: boolean): PartKind | null => {
    if (role === 'dialog' || role === 'alertdialog') return 'dialog';
    if (role === 'complementary') return 'aside';
    if (!top) return null;
    if (role === 'main') return 'main';
    if (role === 'banner') return 'banner';
    if (role === 'navigation') return 'rail';
    if (role === 'region')
      return chats.has(unquote(name).trim().toLocaleLowerCase('tr-TR')) ? 'chats' : 'pane';
    return 'other';
  };
  // Outer nodes first, so that a carved dialog or panel takes its lines from the part around it.
  const claim = (start: number, end: number, part: number) => {
    for (let index = start; index < end; index += 1) owner[index] = part;
  };
  let index = 0;
  let outer = -1;
  while (index < lines.length) {
    const line = lines[index] ?? '';
    const head = node(line);
    if (head === null || indent(line) !== 0) {
      // A stray line at the top (a continuation of a value): it belongs to the part before it.
      if (outer === -1) {
        found.push({ kind: 'other', label: 'text' });
        outer = found.length - 1;
      }
      owner[index] = outer;
      index += 1;
      continue;
    }
    const end = subtreeEnd(lines, index);
    const kind = kindOf(head.role, head.name, true) ?? 'other';
    found.push({
      kind,
      label: clip(`${head.role}${head.name === '' ? '' : ` ${head.name}`}`, 70),
    });
    outer = found.length - 1;
    claim(index, end, outer);
    // Dialogs and panels inside it, outermost only.
    let inner = index + 1;
    while (inner < end) {
      const innerHead = node(lines[inner] ?? '');
      const innerKind = innerHead === null ? null : kindOf(innerHead.role, innerHead.name, false);
      if (innerHead !== null && innerKind !== null) {
        const innerEnd = subtreeEnd(lines, inner);
        found.push({
          kind: innerKind,
          label: clip(`${innerHead.role}${innerHead.name === '' ? '' : ` ${innerHead.name}`}`, 70),
        });
        claim(inner, innerEnd, found.length - 1);
        inner = innerEnd;
      } else inner += 1;
    }
    index = end;
  }
  return found.map((part, number) => {
    const own: number[] = [];
    for (let line = 0; line < lines.length; line += 1) if (owner[line] === number) own.push(line);
    return {
      kind: part.kind,
      label: part.label,
      lines: own,
      size: own.reduce((sum, line) => sum + (lines[line] ?? '').length + 1, 0),
    };
  });
}

/**
 * How many characters each part gets. A banner or other top-level part of at most 300
 * characters is kept whole first (all of them together within a tenth of the budget). The kept
 * parts then share the budget evenly (a part shorter than its share keeps all of it and leaves
 * the rest), then what is left goes to them in their order (dialog, main, list pane, panel); a
 * longer banner, the rail and the chat list get only what the kept parts leave, in that order.
 */
export function shares(parts: readonly Pick<Part, 'kind' | 'size'>[], budget: number): number[] {
  const given = parts.map(() => 0);
  const rank = (kinds: readonly PartKind[]) =>
    parts
      .map((part, index) => ({ part, index }))
      .filter(({ part }) => kinds.includes(part.kind))
      .sort((a, b) => kinds.indexOf(a.part.kind) - kinds.indexOf(b.part.kind) || a.index - b.index);
  let left = budget;
  // A short banner or top-level line (the app's connection state, the prompt to reload after an
  // upgrade) is kept whole before anything else: it costs little and only the app can say it.
  let small = Math.floor(budget / 10);
  for (const { part, index } of rank(SPARE))
    if ((part.kind === 'banner' || part.kind === 'other') && part.size <= SMALL_PART) {
      if (part.size > small) continue;
      given[index] = part.size;
      small -= part.size;
      left -= part.size;
    }
  const kept = rank(KEPT);
  // Even shares, again and again: what a short part does not need goes to the longer ones.
  let open = kept.filter(({ part }) => part.size > 0);
  while (open.length > 0 && left > 0) {
    const share = Math.floor(left / open.length);
    if (share === 0) break;
    for (const { part, index } of open) {
      const take = Math.min(share, part.size - (given[index] ?? 0));
      given[index] = (given[index] ?? 0) + take;
      left -= take;
    }
    open = open.filter(({ part, index }) => (given[index] ?? 0) < part.size);
  }
  for (const { part, index } of [...kept, ...rank(SPARE)]) {
    const take = Math.min(left, part.size - (given[index] ?? 0));
    given[index] = (given[index] ?? 0) + take;
    left -= take;
  }
  return given;
}

function count(size: number): string {
  return size.toLocaleString('en-US');
}

/**
 * The screen as `look` prints it: whole when it fits in `limit`; else each part kept up to its
 * share (whole lines from its start; the first line itself cut when it alone is too long), a
 * line where a part was cut or left out, and a first line that says what was cut and by how much.
 */
export function cutScreen(
  tree: string,
  limit: number,
  chatListNames: readonly string[],
): CutScreen {
  if (tree.length <= limit) return { text: tree, cut: false };
  const lines = tree.split('\n');
  const parts = screenParts(tree, chatListNames);
  // The lines the answer adds (the summary, a mark per part) come out of the same limit: first a
  // generous guess, then what the guess left over goes to the parts once more.
  const reserve = 200 + parts.reduce((sum, part) => sum + part.label.length * 2 + 120, 0);
  let budget = Math.max(0, limit - reserve);
  let text = render(lines, parts, shares(parts, budget), limit);
  for (let tries = 0; tries < 2 && text.length < limit - 1; tries += 1) {
    const wider = render(lines, parts, shares(parts, budget + limit - text.length), limit);
    if (wider.length > limit) break;
    budget += limit - text.length;
    text = wider;
  }
  return { text: text.length <= limit ? text : `${text.slice(0, limit - 1)}…`, cut: true };
}

// ---- the chat list's undrawn rows ------------------------------------------------------------

/**
 * What the page gives about the chat list (a virtual list: only the rows in view are drawn). Read
 * in the page, judged here.
 */
export interface ListFacts {
  /** How many rows are drawn. */
  readonly drawn: number;
  /** `aria-posinset` and `aria-setsize` of the drawn rows that carry them (the app may not). */
  readonly positions: readonly { readonly pos: number; readonly size: number }[];
  /** Whether the list's scroll box scrolls at all (when not, every row is drawn). */
  readonly scrolls: boolean;
  /** Pixels of the scroll box's content above the first drawn row and below the last one. */
  readonly abovePx: number;
  readonly belowPx: number;
  /** The distance from one drawn row to the next, in pixels. */
  readonly pitch: number;
}

/**
 * Rows the list holds and does not draw; `exact` false when guessed from the scroll box, and then
 * `aboveUpTo` and `belowUpTo` are the larger end of the guess (equal to `above` and `below` when
 * exact or when both ends agree).
 */
export interface Undrawn {
  readonly above: number;
  readonly below: number;
  readonly exact: boolean;
  readonly aboveUpTo?: number;
  readonly belowUpTo?: number;
}

/**
 * How much more than a drawn row's pitch the virtual list may set aside for a row it has not yet
 * drawn (measured 2026-12-02: 56.3 px apart when drawn, up to 58 px for a row never drawn, 3 %).
 * Exact once the app's rows carry `aria-posinset`.
 */
const UNDRAWN_SLACK = 1.03;

/**
 * The rows not drawn above and below the drawn ones. The rows' own position in the whole
 * (`aria-posinset` of `aria-setsize`) counts them exactly when every drawn row carries it; else the
 * scroll box's height not covered by drawn rows gives the count. A row drawn before takes the
 * pitch there, one never drawn a little more, and the box does not say which: the count is the
 * range between the two divisions (equal for a short list; the list's few pixels of padding round
 * away). Null when nothing is drawn (nothing to say).
 */
export function undrawnRows(facts: ListFacts): Undrawn | null {
  if (facts.drawn <= 0) return null;
  const valid = facts.positions.filter(
    ({ pos, size }) => Number.isInteger(pos) && Number.isInteger(size) && pos >= 1 && size >= pos,
  );
  const unique = new Set(valid.map(({ pos }) => pos));
  if (valid.length > 0 && unique.size >= facts.drawn) {
    const first = Math.min(...unique);
    const last = Math.max(...unique);
    const size = Math.max(...valid.map(({ size }) => size));
    return { above: first - 1, below: Math.max(0, size - last), exact: true };
  }
  if (!facts.scrolls || !(facts.pitch > 0)) return { above: 0, below: 0, exact: true };
  const rows = (px: number, per: number) => Math.max(0, Math.round(px / per));
  const fewest = (px: number) => rows(px, facts.pitch * UNDRAWN_SLACK);
  const most = (px: number) => Math.max(fewest(px), rows(px, facts.pitch));
  return {
    above: fewest(facts.abovePx),
    below: fewest(facts.belowPx),
    exact: false,
    aboveUpTo: most(facts.abovePx),
    belowUpTo: most(facts.belowPx),
  };
}

/**
 * The line `look` prints after the chat list when it holds rows it does not draw (P20 (hc) (4)):
 * how many and how to reach them. Null when every row is drawn.
 */
export function chatListNote(undrawn: Undrawn | null): string | null {
  if (undrawn === null) return null;
  const aboveUpTo = Math.max(undrawn.above, undrawn.aboveUpTo ?? 0);
  const belowUpTo = Math.max(undrawn.below, undrawn.belowUpTo ?? 0);
  if (aboveUpTo === 0 && belowUpTo === 0) return null;
  const about = undrawn.exact ? '' : 'about ';
  const count = (low: number, high: number) =>
    low === high ? String(low) : `${String(low)} to ${String(high)}`;
  const parts: string[] = [];
  if (belowUpTo > 0) parts.push(`${about}${count(undrawn.below, belowUpTo)} more below`);
  if (aboveUpTo > 0) parts.push(`${about}${count(undrawn.above, aboveUpTo)} above`);
  const one = parts.length === 1 && aboveUpTo + belowUpTo === 1;
  const ways: string[] = [];
  if (belowUpTo > 0) ways.push('scroll down chats shows the rows below');
  if (aboveUpTo > 0) ways.push('scroll up chats the rows above');
  return `chat list: only the rows that fit on the screen are drawn; ${parts.join(' and ')} ${one ? 'is' : 'are'} in the list and not drawn (not missing): ${ways.join(', ')}, and open <title> finds any chat of the list by its title`;
}

/**
 * The tree with `note` as a line of its own right after the list named one of `names` (at the
 * list's depth); at the end when the list is not in the tree (a cut screen left it out).
 */
export function afterList(tree: string, names: readonly string[], note: string): string {
  const lines = tree.split('\n');
  const wanted = new Set(names.map((name) => name.trim().toLocaleLowerCase('tr-TR')));
  for (let index = 0; index < lines.length; index += 1) {
    const head = node(lines[index] ?? '');
    if (head?.role !== 'list') continue;
    if (!wanted.has(unquote(head.name).trim().toLocaleLowerCase('tr-TR'))) continue;
    const end = subtreeEnd(lines, index);
    lines.splice(end, 0, `${' '.repeat(head.depth)}- (${note})`);
    return lines.join('\n');
  }
  return `${tree}\n- (${note})`;
}

/** The cut screen for the given shares: the parts, their marks and the summary line. */
function render(
  lines: readonly string[],
  parts: readonly Part[],
  given: readonly number[],
  limit: number,
): string {
  const keep = new Map<number, string>();
  const marks = new Map<number, string>();
  const whole: string[] = [];
  const cut: string[] = [];
  const out: string[] = [];
  parts.forEach((part, number) => {
    const share = given[number] ?? 0;
    const first = part.lines[0];
    if (first === undefined) return;
    const depth = indent(lines[first] ?? '');
    const pad = ' '.repeat(depth + 2);
    if (share >= part.size) {
      for (const line of part.lines) keep.set(line, lines[line] ?? '');
      whole.push(part.label);
      return;
    }
    if (share === 0) {
      marks.set(
        first,
        `${' '.repeat(depth)}- (${part.label} left out: ${count(part.size)} characters)`,
      );
      out.push(`${part.label} (${count(part.size)} characters)`);
      return;
    }
    let used = 0;
    let last = first;
    for (const line of part.lines) {
      const text = lines[line] ?? '';
      if (used + text.length + 1 > share) {
        // The part's first line alone is longer than its share: its start is kept.
        if (used === 0) {
          keep.set(line, `${text.slice(0, Math.max(0, share - 2))}…`);
          used = share;
          last = line;
        }
        break;
      }
      keep.set(line, text);
      used += text.length + 1;
      last = line;
    }
    marks.set(
      last,
      `${pad}- (... ${part.label} cut here: ${count(part.size - used)} more characters not shown)`,
    );
    cut.push(`${part.label} (${count(used)} of ${count(part.size)} characters shown)`);
  });
  const printed: string[] = [];
  lines.forEach((_, line) => {
    const kept = keep.get(line);
    if (kept !== undefined) printed.push(kept);
    const mark = marks.get(line);
    if (mark !== undefined) printed.push(mark);
  });
  const summary = [
    `(the screen is longer than ${count(limit)} characters, so it is cut`,
    whole.length === 0 ? '' : `; whole: ${whole.join(', ')}`,
    cut.length === 0 ? '' : `; cut at its end: ${cut.join(', ')}`,
    out.length === 0 ? '' : `; left out: ${out.join(', ')}`,
    ')',
  ].join('');
  return `${summary}\n${printed.join('\n')}`;
}
