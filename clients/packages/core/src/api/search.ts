import { notImplementedAsync } from '../notImplemented.js';
import { API_OWNER } from './client.js';
import type { ApiOptions } from './client.js';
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

/** Creates a {@link SearchApi}. (Stub: every call rejects until `m3-client-model`.) */
export function createSearchApi(_options: ApiOptions): SearchApi {
  return {
    search: () => notImplementedAsync('SearchApi.search', API_OWNER),
  };
}

/** A filter of the search box's syntax (plan §3.5.2). */
export type SearchFilterName = 'from' | 'in' | 'before' | 'after';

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
 * client core parses `from:`, `in:`, `before:`, `after:` and maps them to the parameters, names to
 * ids through `resolvers`, a local date to an instant in the host's local time zone). Text that is
 * not a filter stays in `q` as typed (the wire never parses filters). `now` (epoch ms) anchors
 * relative dates. It does not count terms or length: the server's rule (P10,
 * `Yanki.Core.Search.SearchQueryText`) answers `422`. (Stub until `m3-client-model`.)
 */
export function parseSearchInput(
  _input: string,
  _resolvers: SearchInputResolvers,
  _now: number,
): Promise<ParsedSearchInput> {
  return notImplementedAsync('parseSearchInput', API_OWNER);
}
