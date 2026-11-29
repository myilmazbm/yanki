import { createHmac } from 'node:crypto';

/** Version of the probe's report format; bumped when the report changes shape. */
export const probeVersion = '2';

/** `format` of the JSON report. */
export const REPORT_FORMAT = 'yanki-chat-probe/1';

/**
 * Session token of seeded user `ordinal`: base64url without padding of
 * HMAC-SHA256(secret, "yanki-load-session/v1/" + ordinal), the rule of
 * `server/tools/Shared/LoadSessionTokens.cs` (and of `cluster.json`'s `secrets`).
 */
export function deriveSessionToken(secret: string, ordinal: number): string {
  return createHmac('sha256', Buffer.from(secret, 'utf8'))
    .update(`yanki-load-session/v1/${ordinal.toString()}`, 'ascii')
    .digest('base64url');
}

/** A message as the check sees it. */
export interface MessageKey {
  seq: bigint;
  id: string;
  senderId: string;
  clientMsgId: string;
}

/** The client's cursors of one conversation at the end. */
export interface CursorState {
  synced: boolean;
  lastSeq: bigint;
  seqWatermark: bigint;
  /** Spans applied above the watermark: more than zero means a hole is still open. */
  appliedSpans: number;
}

/** What one user's check of one conversation compares. */
export interface ConversationInput {
  /** Messages with `seq` above this are compared (the conversation's `lastSeq` when the probe began). */
  baseline: bigint;
  /** The server's history above `baseline`, `seq` ascending. */
  server: readonly MessageKey[];
  /** The client's stored messages above `baseline`, `seq` ascending. */
  local: readonly MessageKey[];
  /** The conversation row in the client's store; undefined when it does not know the conversation. */
  cursor: CursorState | undefined;
}

/** The result of one user's check of one conversation. */
export interface ConversationCheck {
  serverMessages: number;
  localMessages: number;
  /** On the server, not in the client's store. */
  missing: number;
  /** In the client's store, not on the server. */
  extra: number;
  /** The same `seq` with a different `id`. */
  idMismatches: number;
  /** A `seq` the client's store returned more than once. */
  localDuplicates: number;
  /** The client's watermark is below the server's last `seq`, or a hole is still recorded. */
  cursorBehind: boolean;
  /** The client's store does not know the conversation (or only as a stub). */
  unknown: boolean;
}

/** Compares a user's local state of one conversation with the server's. */
export function checkConversation(input: ConversationInput): ConversationCheck {
  const server = new Map<bigint, string>();
  for (const message of input.server) server.set(message.seq, message.id);
  const seen = new Set<bigint>();
  let localDuplicates = 0;
  let extra = 0;
  let idMismatches = 0;
  for (const message of input.local) {
    if (seen.has(message.seq)) {
      localDuplicates++;
      continue;
    }
    seen.add(message.seq);
    const id = server.get(message.seq);
    if (id === undefined) extra++;
    else if (id !== message.id) idMismatches++;
  }
  let missing = 0;
  for (const seq of server.keys()) if (!seen.has(seq)) missing++;
  const lastServerSeq = input.server.at(-1)?.seq ?? input.baseline;
  const cursor = input.cursor;
  return {
    serverMessages: input.server.length,
    localMessages: input.local.length,
    missing,
    extra,
    idMismatches,
    localDuplicates,
    cursorBehind:
      cursor === undefined ||
      cursor.seqWatermark < lastServerSeq ||
      cursor.lastSeq < lastServerSeq ||
      cursor.appliedSpans > 0,
    unknown: cursor?.synced !== true,
  };
}

/** What one user's sends into one conversation amount to on the server. */
export interface SendCheck {
  sent: number;
  /** Sent `clientMsgId`s with no message on the server. */
  lost: number;
  /** Sent `clientMsgId`s with more than one message on the server. */
  duplicated: number;
  /** Sent messages whose server order differs from the send order (the outbox keeps it). */
  outOfOrder: number;
  /** Sent `clientMsgId`s the client resolved other than exactly once (Ack or own event). */
  resolvedNotOnce: number;
}

/**
 * Checks a user's sends into one conversation: `sent` in send order, `server` the history above
 * the baseline, `resolved` how often the client's outbox reported each `clientMsgId` resolved.
 */
export function checkSends(
  sent: readonly string[],
  senderId: string,
  server: readonly MessageKey[],
  resolved: ReadonlyMap<string, number>,
): SendCheck {
  const copies = new Map<string, number>();
  const order: string[] = [];
  for (const message of server) {
    if (message.senderId !== senderId) continue;
    copies.set(message.clientMsgId, (copies.get(message.clientMsgId) ?? 0) + 1);
    order.push(message.clientMsgId);
  }
  let lost = 0;
  let duplicated = 0;
  let resolvedNotOnce = 0;
  for (const id of sent) {
    const count = copies.get(id) ?? 0;
    if (count === 0) lost++;
    if (count > 1) duplicated++;
    if ((resolved.get(id) ?? 0) !== 1) resolvedNotOnce++;
  }
  const rank = new Map(sent.map((id, index) => [id, index]));
  let outOfOrder = 0;
  let previous = -1;
  for (const id of order) {
    const index = rank.get(id);
    if (index === undefined) continue;
    if (index < previous) outOfOrder++;
    else previous = index;
  }
  return { sent: sent.length, lost, duplicated, outOfOrder, resolvedNotOnce };
}

/** The reasons a set of checks fails, as short English sentences without ids. */
export function failures(
  who: string,
  conversation: string,
  check: ConversationCheck,
  sends: SendCheck,
): string[] {
  const reasons: string[] = [];
  const at = `${who}/${conversation}`;
  if (check.unknown) reasons.push(`${at}: the client does not know the conversation`);
  if (check.missing > 0) reasons.push(`${at}: ${check.missing.toString()} message(s) missing`);
  if (check.extra > 0)
    reasons.push(`${at}: ${check.extra.toString()} message(s) not on the server`);
  if (check.idMismatches > 0) {
    reasons.push(`${at}: ${check.idMismatches.toString()} seq(s) with another id`);
  }
  if (check.localDuplicates > 0) {
    reasons.push(`${at}: ${check.localDuplicates.toString()} duplicate seq(s) in the store`);
  }
  if (check.cursorBehind) reasons.push(`${at}: the watermark does not cover the last seq`);
  if (sends.lost > 0) reasons.push(`${at}: ${sends.lost.toString()} send(s) lost`);
  if (sends.duplicated > 0) {
    reasons.push(`${at}: ${sends.duplicated.toString()} send(s) stored more than once`);
  }
  if (sends.outOfOrder > 0) {
    reasons.push(`${at}: ${sends.outOfOrder.toString()} send(s) out of order`);
  }
  if (sends.resolvedNotOnce > 0) {
    reasons.push(`${at}: ${sends.resolvedNotOnce.toString()} send(s) not resolved exactly once`);
  }
  return reasons;
}
