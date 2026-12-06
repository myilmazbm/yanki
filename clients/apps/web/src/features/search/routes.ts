import { createRoute } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';
import { SectionError } from '../../shell/PartBoundary.tsx';

/** What the search screen keeps in its address: Back returns to the same results. */
export interface SearchParams {
  /** The field as typed (terms, phrases and typed filters). */
  q?: string;
  /** The conversation control. */
  in?: string;
  /** The person control: sender ids, comma separated. */
  from?: string;
  /** The date controls: local dates `YYYY-MM-DD`; `until` is included. */
  after?: string;
  until?: string;
  /** M4: the "with files" control. */
  has?: 'file';
}

const ID = /^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/i;
const DAY = /^\d{4}-\d{2}-\d{2}$/;

function text(value: unknown, test?: RegExp): string | undefined {
  if (typeof value !== 'string' || value === '') return undefined;
  return test === undefined || test.test(value) ? value : undefined;
}

/**
 * `/search`: message search (K9) in the rail's Search entry, opened from anywhere by its shortcut
 * (`attach.ts`). Its screen is a lazy chunk, out of the first load.
 * A section whose code cannot be loaded shows a note in its area and loads when the connection is
 * back (`SectionError`); the rail and the shell stay.
 */
export const searchRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'search',
  validateSearch: validateSearchParams,
  errorComponent: SectionError,
}).lazy(() => import('./search.lazy.ts').then((module) => module.Route));

/** The search parameters of `/search`; anything else in the address is dropped. */
export function validateSearchParams(search: Record<string, unknown>): SearchParams {
  const params: SearchParams = {};
  const q = text(search.q);
  const conversation = text(search.in, ID);
  const from = text(search.from)
    ?.split(',')
    .filter((id) => ID.test(id))
    .join(',');
  const after = text(search.after, DAY);
  const until = text(search.until, DAY);
  if (q !== undefined) params.q = q;
  if (conversation !== undefined) params.in = conversation;
  if (from !== undefined && from !== '') params.from = from;
  if (after !== undefined) params.after = after;
  if (until !== undefined) params.until = until;
  if (search.has === 'file') params.has = 'file';
  return params;
}
