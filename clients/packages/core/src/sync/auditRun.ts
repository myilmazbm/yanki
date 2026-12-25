import type { ChatApi } from '../api/client.js';
import { isYankiApiError } from '../api/errors.js';
import type { OpsApi } from '../api/ops.js';
import type { AuditDigest, ClientErrorReport } from '../api/types.js';
import type { Logger } from '../logger.js';
import { devicePlatform } from '../platform/devicePlatform.js';
import type { KvStore, StoredConversation } from '../storage/Storage.js';
import type { TimerHost } from '../time.js';
import type { ClientDescriptor } from '../ws/types.js';
import type { SyncEngine } from './engine.js';
import type { LossAuditOptions, LossAuditResult } from './lossAudit.js';
import { isYankiFeatureLevelError } from './featureLevel.js';
import { auditDigest, DEFAULT_LOSS_AUDIT_BUDGET } from './lossAudit.js';

/**
 * The loss audit's client side (docs/m3-plan.md T12; docs/protocol.md "Kayıp denetimi özeti
 * (T12)"): the conversations changed since the last completed run are compared with the server's
 * digest of their newest held range (at most 1,000 seqs), only where the client has caught up
 * (`W ≥ B'`, no open hole in `[A, B']`, `Wr ≥ R`). Otherwise, and on a difference, the client
 * runs the usual fill and asks for the same range once more; only a difference that lasts through
 * that second check is reported (`audit_mismatch`). The visibility frontier the local digest leaves
 * out is known only from `/sync`, so a difference counts only when a `/sync` that left after its
 * answers was applied and the difference is still there. A run makes at most two: one at the first
 * difference while caught up, so that the usual fill can heal it, and one after the last
 * conversation, for every difference that lasted. When that one fails the differences are
 * undecided: neither reported nor marked as checked, and the run is not completed (`reported` is
 * `false`), so the application runs it again soon. Completion is reported with the counts
 * (`audit_completed`). The day's request budget is kept in the key/value area.
 *
 * Only on a node that announced the audit (`Welcome.limits.lossAuditEnabled`, P17 (c): while the
 * node's option is off the audit adds work to no path): otherwise a run asks nothing and reports
 * nothing. The announcement is read again between conversations: a reconnect whose `Welcome` no
 * longer carries it ends the run like an abort, and the result says `disabled`. An aborted run
 * (the client stopped) sends no completion report either.
 */

const STATE_KEY = 'yanki.audit.v1';
/** The widest range one digest request may name (`B − A + 1 ≤ 1000`). */
const MAX_RANGE = 999n;

interface AuditState {
  /** UTC day `YYYY-MM-DD` the request count belongs to. */
  day: string;
  requests: number;
  /** `conversationId → "lastSeq:lastRev"` at its last check. */
  checked: Record<string, string>;
}

export interface AuditDeps {
  engine: SyncEngine;
  api: ChatApi;
  ops: OpsApi;
  kv: KvStore;
  timers: TimerHost;
  logger: Logger;
  /**
   * Entries of the queue in permanent failure now: the failed sends (a failed edit, delete or
   * reaction leaves the queue, T14 rule 5).
   */
  failedOperations: () => number;
  /**
   * Whether the latest `Welcome` of this client announced the loss audit
   * (`limits.lossAuditEnabled`). While it did not, a run sends nothing; read before the run and
   * again between conversations.
   */
  announced: () => boolean;
  /**
   * The host's own description (`Hello.client`, the chat client's `client` option): both reports
   * carry its platform and version, the ones the server keeps in the session-day's row.
   */
  client: Pick<ClientDescriptor, 'platform' | 'appVersion'>;
}

/** The report fields of `client`. */
function origin(client: AuditDeps['client']): Pick<ClientErrorReport, 'platform' | 'appVersion'> {
  return { platform: devicePlatform(client.platform), appVersion: client.appVersion };
}

function day(ms: number): string {
  return new Date(ms).toISOString().slice(0, 10);
}

async function readState(kv: KvStore, today: string): Promise<AuditState> {
  try {
    const raw = await kv.get(STATE_KEY);
    const parsed = raw === undefined ? undefined : (JSON.parse(raw) as Partial<AuditState>);
    const checked = parsed?.checked ?? {};
    if (parsed?.day !== today) return { day: today, requests: 0, checked };
    return { day: today, requests: parsed.requests ?? 0, checked };
  } catch {
    return { day: today, requests: 0, checked: {} };
  }
}

type Outcome = 'match' | 'unchecked' | 'budget' | { differs: AuditDigest };

export async function runLossAudit(
  deps: AuditDeps,
  options: LossAuditOptions = {},
): Promise<LossAuditResult> {
  const { engine, api, kv, timers } = deps;
  if (!deps.announced()) {
    return {
      conversationsChecked: 0,
      mismatches: 0,
      failedOperations: 0,
      requests: 0,
      budgetExhausted: false,
      reported: false,
      disabled: true,
    };
  }
  const budget = options.budget?.requestsPerDay ?? DEFAULT_LOSS_AUDIT_BUDGET.requestsPerDay;
  const state = await readState(kv, day(timers.now()));
  /** What was checked before this run: an aborted run keeps none of its own marks. */
  const checkedBefore = { ...state.checked };
  let requests = 0;
  let checked = 0;
  let mismatches = 0;
  let budgetExhausted = false;
  /** A `/sync` for a first difference while caught up was awaited in this run (at most one). */
  let reconciled = false;

  const ask = async (id: string, from: bigint, to: bigint): Promise<AuditDigest | null> => {
    if (state.requests >= budget) return null;
    state.requests += 1;
    requests += 1;
    return api.auditDigest(id, from, to);
  };

  /** Caught up for this answer, and the local digest of `[A, B']` when so. */
  const local = async (id: string, digest: AuditDigest): Promise<string | null> => {
    const c = engine.conversation(id);
    if (c === undefined) return null;
    const to = digest.toSeq;
    if (
      c.seqWatermark < to ||
      c.revWatermark < digest.lastRev ||
      c.historyFrontier >= digest.fromSeq
    ) {
      return null;
    }
    if (to < digest.fromSeq) return auditDigest([]);
    const messages = await engine.listMessages(id, {
      afterSeq: digest.fromSeq - 1n,
      limit: Number(to - digest.fromSeq + 1n),
    });
    return auditDigest(
      messages
        .filter((m) => m.seq <= to && m.seq >= c.visibleFromSeq)
        .map((m) => ({ seq: m.seq, id: m.id, rev: m.rev })),
    );
  };

  const audit = async (c: StoredConversation): Promise<Outcome> => {
    const low = c.historyFrontier + 1n;
    const from = [low, c.visibleFromSeq, c.seqWatermark - MAX_RANGE].reduce((a, b) =>
      a > b ? a : b,
    );
    const to = c.seqWatermark;
    const first = await ask(c.id, from, to);
    if (first === null) return 'budget';
    const mineFirst = await local(c.id, first);
    if (mineFirst === first.digest) return 'match';
    if (mineFirst !== null && !reconciled) {
      // A difference where the client thought it had caught up. One cause is not a loss: a
      // visibility frontier the client has not read yet (removed and re-added without history
      // since its last /sync): the server leaves out what the client still holds, and only the
      // /sync row tells the client (applying it resets the conversation, "İstemcinin imleçleri"
      // rule 3). So the engine reconciles as it always does, then the usual fill follows. Once
      // per run: a later difference goes to the fill, and what lasts is judged after the loop.
      reconciled = true;
      await engine.reconcile();
    }
    // Not caught up, or a difference: the usual fill, then the same range once more.
    await engine.fillNow(c.id);
    const second = await ask(c.id, from, to);
    if (second === null) return 'budget';
    const mine = await local(c.id, second);
    if (mine === null) return 'unchecked';
    return mine === second.digest ? 'match' : { differs: second };
  };

  const report = async (digest: AuditDigest): Promise<void> => {
    deps.logger.warn('loss audit found a difference', { count: digest.count });
    await deps.ops
      .reportClientError({
        kind: 'audit_mismatch',
        message: 'loss audit digest differs after a fill',
        occurredAt: timers.now(),
        ...origin(deps.client),
        context: {
          fromSeq: digest.fromSeq.toString(),
          toSeq: digest.toSeq.toString(),
          serverCount: digest.count,
        },
      })
      .catch(() => undefined);
  };

  const targets = engine
    .conversations()
    .filter((c) => c.synced)
    .sort((a, b) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0));
  /** The latest `Welcome` stopped announcing the audit during this run. */
  let withdrawn = false;
  /** The `/sync` that decides the lasting differences failed. */
  let undecided = false;
  /** Differences that lasted through the second check, judged after the loop. */
  const lasting: { id: string; mark: string; digest: AuditDigest }[] = [];
  for (const c of targets) {
    if (options.signal?.aborted === true) break;
    if (!deps.announced()) {
      withdrawn = true;
      break;
    }
    const mark = `${c.lastSeq.toString()}:${c.lastRev.toString()}`;
    if (state.checked[c.id] === mark) continue;
    if (c.seqWatermark <= c.historyFrontier) {
      state.checked[c.id] = mark; // nothing held to compare
      continue;
    }
    let outcome: Outcome;
    try {
      outcome = await audit(c);
    } catch (error) {
      deps.logger.warn('a loss audit request failed', { error });
      // The server's budget is spent (429), or the node is below level 3: every further request
      // would fail the same way, so the run stops here and reports what it checked.
      if (isYankiApiError(error) && error.status === 429) {
        budgetExhausted = true;
        break;
      }
      if (isYankiFeatureLevelError(error)) break;
      continue;
    }
    if (outcome === 'budget') {
      budgetExhausted = true;
      break;
    }
    if (outcome === 'unchecked') continue;
    if (outcome !== 'match') {
      lasting.push({ id: c.id, mark, digest: outcome.differs });
      continue;
    }
    checked += 1;
    state.checked[c.id] = mark;
  }
  if (lasting.length > 0 && !withdrawn && options.signal?.aborted !== true) {
    if (await engine.reconcile()) {
      for (const { id, mark, digest } of lasting) {
        const mine = await local(id, digest);
        // The frontier moved, or the user left: the answer is about another range.
        if (mine === null) continue;
        checked += 1;
        state.checked[id] = mark;
        if (mine === digest.digest) continue;
        mismatches += 1;
        await report(digest);
      }
    } else {
      undecided = true;
      deps.logger.warn('loss audit differences left undecided: /sync failed', {
        count: lasting.length,
      });
    }
  }
  // A reconnect during the last conversation may have withdrawn it too.
  if (!withdrawn && !deps.announced()) withdrawn = true;
  const aborted = options.signal?.aborted === true || withdrawn;
  if (aborted) {
    // Its counts are partial: the next run checks these conversations again and reports them. An
    // audit_mismatch already sent is sent again then if the difference remains: dropping its mark
    // keeps the mismatch in the completion report's counts (LossAuditOptions.signal).
    state.checked = checkedBefore;
  } else {
    // Conversations the user left are not checked again.
    const present = new Set(targets.map((c) => c.id));
    for (const id of Object.keys(state.checked)) {
      if (!present.has(id)) Reflect.deleteProperty(state.checked, id);
    }
  }
  await kv.set(STATE_KEY, JSON.stringify(state)).catch(() => undefined);
  const failedOperations = deps.failedOperations();
  let reported = false;
  if (!aborted && !undecided) {
    try {
      await deps.ops.reportClientError({
        kind: 'audit_completed',
        message: 'loss audit completed',
        occurredAt: timers.now(),
        ...origin(deps.client),
        audit: { conversationsChecked: checked, mismatches, failedOperations },
      });
      reported = true;
    } catch (error) {
      deps.logger.warn('the loss audit report did not reach the server', { error });
    }
  }
  return {
    conversationsChecked: checked,
    mismatches,
    failedOperations,
    requests,
    budgetExhausted,
    reported,
    disabled: withdrawn,
  };
}
