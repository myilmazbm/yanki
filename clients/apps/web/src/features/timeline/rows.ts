import { latestFailure } from '../../data/index.ts';
import type { FailureNote, TimelineEntry } from '../../data/index.ts';

/** Consecutive messages of one sender within this time share a header (Spike C's rule). */
export const GROUP_WINDOW_MS = 5 * 60 * 1000;

/** What a row of the timeline shows of an entry, independent of its neighbours. */
export interface RowFacts {
  readonly senderId: string;
  /** Server time of a stored message; local send time of a pending one; `0` when unknown. */
  readonly at: number;
  readonly seq: bigint | undefined;
  /** Deleted or of a kind the client cannot draw: never part of a group. */
  readonly plain: boolean;
}

export function rowFacts(entry: TimelineEntry, self: string | null): RowFacts {
  if (entry.kind === 'pending')
    return { senderId: self ?? '', at: entry.entry.createdAt, seq: undefined, plain: false };
  const { message, view } = entry;
  return {
    senderId: message.senderId,
    at: message.createdAt,
    seq: message.seq,
    plain:
      message.deletedAt !== undefined ||
      view.pending.includes('delete') ||
      message.kind === CALL_KIND ||
      !isKnownKind(message.kind),
  };
}

/** `MessageKind.FILE` (docs/protocol.md "Dosya mesajı (T10)"): files with an optional caption. */
export const FILE_KIND = 2;

/**
 * `MessageKind.CALL`: a call card (M5). The same number as `CALL_KIND` of `text/callLine.ts`,
 * written again here: the lazy message actions import this module, and a lazy import of a
 * first-load module used to split it out of the first load (since m5-web-diet it no longer does,
 * README "İlk yük"; the copy is harmless).
 */
export const CALL_KIND = 3;

/** `MessageKind` values this client draws (docs/protocol.md: an unknown kind is a placeholder). */
export function isKnownKind(kind: number | undefined): boolean {
  return kind === undefined || kind === 0 || kind === FILE_KIND || kind === CALL_KIND;
}

/** A message of this kind can be edited: text and file messages; a call card never (M5). */
export function isEditableKind(kind: number | undefined): boolean {
  return kind !== CALL_KIND && isKnownKind(kind);
}

/** Local calendar day of a time, as a comparable number (`0` for an unknown time). */
export function dayOf(at: number): number {
  if (at <= 0) return 0;
  const date = new Date(at);
  return date.getFullYear() * 10_000 + (date.getMonth() + 1) * 100 + date.getDate();
}

/** The row starts a new day: a day separator goes above it. */
export function startsDay(row: RowFacts, previous: RowFacts | undefined): boolean {
  if (row.at <= 0) return false;
  return previous === undefined || dayOf(previous.at) !== dayOf(row.at);
}

/** The row continues the previous one's group: no avatar, name or header line. */
export function continuesGroup(row: RowFacts, previous: RowFacts | undefined): boolean {
  if (previous === undefined || row.plain || previous.plain) return false;
  if (row.senderId !== previous.senderId || row.at <= 0 || previous.at <= 0) return false;
  if (dayOf(row.at) !== dayOf(previous.at)) return false;
  return row.at - previous.at >= 0 && row.at - previous.at < GROUP_WINDOW_MS;
}

/**
 * How a row joins the row above it, as two flags: a row gets these instead of its neighbour, so
 * a change of one message (a reaction, an edit) does not render the row below it.
 */
export function groupingOf(
  entry: TimelineEntry,
  previous: TimelineEntry | undefined,
  self: string | null,
): { readonly continued: boolean; readonly newDay: boolean } {
  const row = rowFacts(entry, self);
  const above = previous === undefined ? undefined : rowFacts(previous, self);
  return { continued: continuesGroup(row, above), newDay: startsDay(row, above) };
}

/** Something of this row waits for the connection: a send, or a change of the message. */
export function queued(entry: TimelineEntry): boolean {
  return entry.kind === 'pending' || entry.view.pending.length > 0;
}

/**
 * The refused edit, delete or reaction of a stored entry, from its conversation's notes (read
 * once by the list, `useOperationFailures`); a send's failure is the pending row's own.
 */
export function failureOf(
  notes: readonly FailureNote[],
  entry: TimelineEntry,
): FailureNote | undefined {
  if (notes.length === 0 || entry.kind !== 'message') return undefined;
  return latestFailure(notes, entry.view.id, entry.view.clientMsgId);
}
