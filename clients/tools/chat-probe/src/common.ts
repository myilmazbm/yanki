// What the two-user probe and the passenger mode share.
import type { ChatApi, ChatMessageRecord } from '@yanki/core';
import type { MessageKey } from './probe.js';

/** A run that cannot give a verdict (placement, cluster state); exit 3. */
export class InvalidRun extends Error {
  override readonly name = 'InvalidRun';
}

export class TimeoutError extends Error {
  override readonly name = 'TimeoutError';
}

export function note(message: string): void {
  process.stderr.write(`chat-probe: ${message}\n`);
}

export function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

export async function waitFor(
  what: string,
  condition: () => boolean | Promise<boolean>,
  timeoutMs: number,
  pollMs = 100,
): Promise<number> {
  const started = performance.now();
  for (;;) {
    if (await condition()) return performance.now() - started;
    if (performance.now() - started > timeoutMs) {
      throw new TimeoutError(`${what} did not happen within ${timeoutMs.toString()} ms`);
    }
    await sleep(pollMs);
  }
}

export function round(ms: number): number {
  return Math.round(ms);
}

/** `userId` of a session token, from the server (`GET /api/v1/auth/session`). */
export async function userIdOf(httpUrl: string, token: string): Promise<string> {
  const response = await fetch(new URL('/api/v1/auth/session', httpUrl), {
    headers: { Authorization: `Bearer ${token}`, Accept: 'application/json' },
  });
  if (response.status !== 200) {
    throw new InvalidRun(
      `the session of a seeded user answered ${response.status.toString()} (is the run secret the cluster's?)`,
    );
  }
  const body = (await response.json()) as { userId?: unknown };
  if (typeof body.userId !== 'string') throw new Error('the session response has no userId');
  return body.userId.toLowerCase();
}

/** The server's history of a conversation above `afterSeq`. */
export async function serverHistory(
  api: ChatApi,
  conversationId: string,
  afterSeq: bigint,
): Promise<ChatMessageRecord[]> {
  const all: ChatMessageRecord[] = [];
  let cursor = afterSeq;
  for (;;) {
    const page = await api.history(conversationId, { afterSeq: cursor, limit: 100 });
    all.push(...page.messages);
    if (!page.hasMore || page.rangeTo <= cursor) return all;
    cursor = page.rangeTo;
  }
}

export const keyOf = (m: ChatMessageRecord): MessageKey => ({
  seq: m.seq,
  id: m.id,
  senderId: m.senderId,
  clientMsgId: m.clientMsgId,
});
