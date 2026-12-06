import { foldName } from '../text/foldName.js';
import type { ApiOptions } from './client.js';
import { createHttpCaller, withQuery } from './http.js';
import { nextCursor, parseSearchResult, requireArray } from './parse.js';
import type { SearchPage, SearchQuery } from './types.js';

/**
 * Message search (docs/protocol.md "Arama (M3, T10)"). Results are not sync state (T14): the app
 * shows them in the server's order and, on a click, jumps to the message (`ChatClient.loadAround`,
 * P19 f). Feature level 3: `ChatClient.searchApi` is behind the core's one gate (P19 g).
 */
export interface SearchApi {
  /**
   * `GET /api/v1/search`. Errors: `400` (format, empty query without a filter, a cursor the search
   * node refused), `404` (`in` names a conversation the caller is not in), `422` (query length,
   * term count, `from` count, too many memberships without `in`), `429`, `503` (no ready search node).
   */
  search(query: SearchQuery): Promise<SearchPage>;
}

/** Creates a {@link SearchApi}. */
export function createSearchApi(options: ApiOptions): SearchApi {
  const http = createHttpCaller(options);
  const instant = (ms: number | undefined): string | undefined =>
    ms === undefined ? undefined : new Date(ms).toISOString();
  return {
    search: (query) =>
      http.object(
        'GET',
        withQuery('/api/v1/search', {
          q: query.q,
          from: query.from,
          in: query.in,
          after: instant(query.after),
          before: instant(query.before),
          has: query.has,
          limit: query.limit,
          cursor: query.cursor,
        }),
        [200],
        (body) => {
          const page: SearchPage = {
            results: requireArray(body, 'results').map(parseSearchResult),
          };
          const cursor = nextCursor(body);
          if (cursor !== undefined) page.nextCursor = cursor;
          return page;
        },
      ),
  };
}

/** A filter of the search box's syntax (plan §3.5.2; `has` since M4). */
export type SearchFilterName = 'from' | 'in' | 'before' | 'after' | 'has';

/**
 * What {@link parseSearchInput} needs to turn names into ids. Both are the app's: `user` typically
 * asks the directory (`DirectoryApi.search`) or its cache, `conversation` the local conversation
 * list.
 */
export interface SearchInputResolvers {
  /** The user ids a `from:` value names (none when it names nobody). */
  user(text: string): Promise<readonly string[]>;
  /** The conversation id an `in:` value names, or `undefined`. */
  conversation(text: string): Promise<string | undefined>;
}

/** The result of {@link parseSearchInput}. */
export interface ParsedSearchInput {
  /** The request: `q` is what remains of the text after the filters were taken out. */
  query: SearchQuery;
  /** Filters whose value could not be read or resolved; they are left out of `query`. */
  unresolved: readonly { filter: SearchFilterName; value: string }[];
}

/**
 * Turns what the user typed into a {@link SearchQuery} (docs/protocol.md "Arama (M3, T10)": the
 * client core parses `from:`, `in:`, `before:`, `after:` and `has:` and maps them to the parameters, names to
 * ids through `resolvers`, a local date to an instant in the host's local time zone). Text that is
 * not a filter stays in `q` as typed (the wire never parses filters). `now` (epoch ms) anchors
 * relative dates. It does not count terms or length: the server's rule (P10,
 * `Yanki.Core.Search.SearchQueryText`) answers `422`.
 *
 * The syntax:
 * - A filter is a word outside double quotes that starts with `from:`, `in:`, `before:`,
 *   `after:` or `has:` (any letter case). Its value is the rest of the word, or a double-quoted text right
 *   after the colon (`from:"Ali Veli"`; an unclosed quote runs to the end, as in `q`).
 * - `from:` names a user (a leading `@` is dropped); it may repeat, and the ids of every `from:`
 *   are sent (an OR on the server). `in:` names one conversation (a leading `#` is dropped); a
 *   second `in:` is unresolved.
 * - `before:` and `after:` take a local date — `YYYY-MM-DD`, `DD.MM.YYYY`, `today`/`bugün` or
 *   `yesterday`/`dün` — or an RFC 3339 instant with its offset. A date stands for its local
 *   midnight and keeps the wire's rule (`after ≤ createdAt < before`): `after:D` includes the day
 *   D, `before:D` ends before it (`after:bugün` is today's messages). An instant is used as is.
 *   Repeated, the tightest bound wins.
 * - `has:file` (M4; the value in any letter case) keeps only messages with files; any other value is
 *   unresolved.
 * - A filter whose value is empty, unreadable or names nobody is reported in `unresolved` and
 *   left out of both the parameters and `q`.
 * - Every other word, quoted phrases included, goes to `q` in its order, single spaces between.
 */
export async function parseSearchInput(
  input: string,
  resolvers: SearchInputResolvers,
  now: number,
): Promise<ParsedSearchInput> {
  const query: SearchQuery = {};
  const unresolved: { filter: SearchFilterName; value: string }[] = [];
  const text: string[] = [];
  const from: string[] = [];
  for (const token of tokenize(input)) {
    if (token.filter === undefined) {
      text.push(token.raw);
      continue;
    }
    const { filter, value } = token;
    const fail = (): void => {
      unresolved.push({ filter, value });
    };
    if (value === '') {
      fail();
      continue;
    }
    switch (filter) {
      case 'from': {
        const ids = await resolvers.user(value.replace(/^@/, ''));
        if (ids.length === 0) fail();
        for (const id of ids) if (!from.includes(id.toLowerCase())) from.push(id.toLowerCase());
        break;
      }
      case 'in': {
        const id =
          query.in === undefined
            ? await resolvers.conversation(value.replace(/^#/, ''))
            : undefined;
        if (id === undefined) fail();
        else query.in = id.toLowerCase();
        break;
      }
      case 'before': {
        const bound = parseDateBound(value, now);
        if (bound === undefined) fail();
        else query.before = Math.min(query.before ?? Infinity, bound);
        break;
      }
      case 'after': {
        const bound = parseDateBound(value, now);
        if (bound === undefined) fail();
        else query.after = Math.max(query.after ?? -Infinity, bound);
        break;
      }
      case 'has': {
        if (value.toLowerCase() === 'file') query.has = 'file';
        else fail();
        break;
      }
    }
  }
  if (from.length > 0) query.from = from;
  const q = text.join(' ');
  if (q !== '') query.q = q;
  return { query, unresolved };
}

interface SearchToken {
  raw: string;
  filter?: SearchFilterName;
  value: string;
}

const FILTER_PATTERN = /^(from|in|before|after|has):/i;
const SPACE = /\s/u;

/** Words of the input; a quoted phrase is one word, a filter word carries its name and value. */
function tokenize(input: string): SearchToken[] {
  const tokens: SearchToken[] = [];
  let i = 0;
  /** The index after a quoted text opening at `open` (an unclosed quote runs to the end). */
  const closeQuote = (open: number): number => {
    const close = input.indexOf('"', open + 1);
    return close < 0 ? input.length : close + 1;
  };
  while (i < input.length) {
    if (SPACE.test(input.charAt(i))) {
      i += 1;
      continue;
    }
    const start = i;
    const filter = FILTER_PATTERN.exec(input.slice(i))?.[1];
    if (filter !== undefined) {
      const valueStart = i + filter.length + 1;
      let value: string;
      if (input.charAt(valueStart) === '"') {
        i = closeQuote(valueStart);
        value = input.slice(
          valueStart + 1,
          input.charAt(i - 1) === '"' && i - 1 > valueStart ? i - 1 : i,
        );
      } else {
        i = valueStart;
        while (i < input.length && !SPACE.test(input.charAt(i))) i += 1;
        value = input.slice(valueStart, i);
      }
      tokens.push({
        raw: input.slice(start, i),
        filter: filter.toLowerCase() as SearchFilterName,
        value: value.trim(),
      });
      continue;
    }
    while (i < input.length && !SPACE.test(input.charAt(i))) {
      i = input.charAt(i) === '"' ? closeQuote(i) : i + 1;
    }
    tokens.push({ raw: input.slice(start, i), value: '' });
  }
  return tokens;
}

/** The instant of a bound: a local day's midnight, or an instant as is; `undefined` when unreadable. */
function parseDateBound(value: string, now: number): number | undefined {
  if (/^\d{4}-\d{2}-\d{2}T/.test(value)) {
    if (!/(Z|[+-]\d{2}:\d{2})$/i.test(value)) return undefined;
    const ms = Date.parse(value);
    return Number.isNaN(ms) ? undefined : ms;
  }
  let day: [number, number, number] | undefined;
  const folded = foldName(value);
  const today = new Date(now);
  if (folded === 'today' || folded === 'bugun') {
    day = [today.getFullYear(), today.getMonth() + 1, today.getDate()];
  } else if (folded === 'yesterday' || folded === 'dun') {
    day = [today.getFullYear(), today.getMonth() + 1, today.getDate() - 1];
  } else {
    const iso = /^(\d{4})-(\d{1,2})-(\d{1,2})$/.exec(value);
    const dotted = /^(\d{1,2})\.(\d{1,2})\.(\d{4})$/.exec(value);
    if (iso !== null) day = [Number(iso[1]), Number(iso[2]), Number(iso[3])];
    else if (dotted !== null) day = [Number(dotted[3]), Number(dotted[2]), Number(dotted[1])];
    else return undefined;
    // A calendar date that does not exist (31.02.2026) is unreadable, not rolled over.
    const check = new Date(day[0], day[1] - 1, day[2]);
    if (
      check.getFullYear() !== day[0] ||
      check.getMonth() !== day[1] - 1 ||
      check.getDate() !== day[2]
    ) {
      return undefined;
    }
  }
  const [year, month, date] = day;
  return new Date(year, month - 1, date).getTime();
}
