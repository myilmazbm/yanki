import type { SearchQuery } from '@yanki/core';
import { normalizeId } from '@yanki/hooks';

/** docs/protocol.md "Arama (M3, T10)": `q` at most 256 UTF-16 units and 16 terms; `from` at most 20. */
export const MAX_QUERY_UNITS = 256;
export const MAX_TERMS = 16;
export const MAX_FROM = 20;

/** The filters entered as controls, beside the ones typed in the field. */
export interface SearchControls {
  /** One conversation id. */
  readonly in?: string | undefined;
  /** Sender ids. */
  readonly from: readonly string[];
  /** A local date `YYYY-MM-DD`: messages from its start on. */
  readonly after?: string | undefined;
  /** A local date `YYYY-MM-DD`, included: messages before the next day's start. */
  readonly until?: string | undefined;
  /** M4: only messages with files (`has=file`). */
  readonly hasFile?: boolean | undefined;
}

/** Why a query is not sent: the server would refuse it with 422 (or it asks for nothing). */
export type LocalRefusal = 'empty' | 'tooLong' | 'tooManyTerms' | 'tooManyPeople' | 'badRange';

/** The local midnight of a `YYYY-MM-DD` date, `days` later; `undefined` when unreadable. */
export function localDay(value: string, days = 0): number | undefined {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value);
  if (match === null) return undefined;
  const [, year, month, day] = match;
  const date = new Date(Number(year), Number(month) - 1, Number(day) + days);
  return Number.isNaN(date.getTime()) ? undefined : date.getTime();
}

/** The terms of `q` as the server counts them: quotes only group, empty parts do not count. */
export function countTerms(q: string): number {
  return q
    .replaceAll('"', ' ')
    .split(/\s+/u)
    .filter((part) => part !== '').length;
}

/**
 * The request from what the field parsed and the controls: the senders of both (an OR on the
 * server), the control's conversation over a typed one, the tightest date bounds. Checked here
 * against the protocol's limits, so a query the server would refuse is told before any request.
 */
export function mergeQuery(
  parsed: SearchQuery,
  controls: SearchControls,
): { query: SearchQuery } | { refusal: LocalRefusal } {
  const query: SearchQuery = {};
  const q = parsed.q?.trim() ?? '';
  if (q !== '') query.q = q;
  const from = [...new Set([...(parsed.from ?? []), ...controls.from.map(normalizeId)])];
  if (from.length > 0) query.from = from;
  const conversation = controls.in ?? parsed.in;
  if (conversation !== undefined) query.in = normalizeId(conversation);
  const after = [parsed.after, controls.after === undefined ? undefined : localDay(controls.after)]
    .filter((value): value is number => value !== undefined)
    .reduce<number | undefined>(
      (max, value) => (max === undefined ? value : Math.max(max, value)),
      undefined,
    );
  const before = [
    parsed.before,
    controls.until === undefined ? undefined : localDay(controls.until, 1),
  ]
    .filter((value): value is number => value !== undefined)
    .reduce<number | undefined>(
      (min, value) => (min === undefined ? value : Math.min(min, value)),
      undefined,
    );
  if (after !== undefined) query.after = after;
  if (before !== undefined) query.before = before;
  if (parsed.has !== undefined || controls.hasFile === true) query.has = 'file';

  if (
    query.q === undefined &&
    query.from === undefined &&
    query.in === undefined &&
    after === undefined &&
    before === undefined &&
    query.has === undefined
  )
    return { refusal: 'empty' };
  if (q.length > MAX_QUERY_UNITS) return { refusal: 'tooLong' };
  if (countTerms(q) > MAX_TERMS) return { refusal: 'tooManyTerms' };
  if (from.length > MAX_FROM) return { refusal: 'tooManyPeople' };
  if (after !== undefined && before !== undefined && after >= before)
    return { refusal: 'badRange' };
  return { query };
}
