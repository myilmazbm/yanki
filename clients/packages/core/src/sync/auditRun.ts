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
 * (`W ≥ B'`, no open hole in `[A, B']`, `Wr ≥ R`) and is not ahead of the answer (no held message
 * of `[A, B']` has `rev > R`: a change that arrived while the answer was on its way). An answer the
 * client is ahead of is asked for again, at most twice per conversation in a run. When the client
 * is behind, and on a difference, it runs the usual fill and asks for the same range once more;
 * only a difference that lasts through that second check is reported (`audit_mismatch`).
 *
 * The visibility frontier the local digest leaves out is known only from `/sync`, so a difference
 * counts only when a `/sync` that left after its answers was applied and the difference is still
 * there. A run makes one at the first difference while caught up, so that the usual fill can heal
 * it, and one after the last conversation for every difference that lasted; an answer asked for
 * again at that point (the client was ahead) and still different needs one more, so at most two
 * more follow.
 *
 * What was not judged is undecided: a difference whose second check or `/sync` could not be made,
 * and a conversation whose every answer the client was ahead of. It is neither reported nor marked
 * as checked, and the run is not completed (`reported` is `false`), so the application runs it
 * again. Undecided conversations are stored, and no later run is completed before each of them was
 * judged, was reset by a `/sync`, or the user left it. One is judged over the range in question and
 * then over what follows it, range by range up to `W`, in the same run when it can. A mismatch
 * stays stored the same way until a completion report that counts it was delivered; its
 * `audit_mismatch` is sent once per range and UTC day meanwhile.
 *
 * Known open case (docs/client-core.md): only `(H, W]` is compared, so when `H` passed the range in
 * question without a reset (the skip of a gap of more than 500 messages), that range is given up
 * unjudged and the run may complete.
 * Completion is reported with the counts (`audit_completed`). The day's request budget is kept in
 * the key/value area.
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
/** How often one run asks for a conversation's range again because the client was ahead. */
const AGAIN = 2;
/** The pause after a refused digest request whose answer named none. */
const REFUSED_PAUSE_MS = 3_600_000;

interface AuditState {
  /** UTC day `YYYY-MM-DD` the request count belongs to. */
  day: string;
  requests: number;
  /** `conversationId → "lastSeq:lastRev"` at its last check. */
  checked: Record<string, string>;
  /**
   * Undecided conversations of any day and the first seq of the range in question: no run is
   * completed while one is left.
   */
  open: Record<string, string>;
  /** `"<conversationId>:<first seq>"` of the open mismatches already sent on `day`. */
  sent: string[];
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
    const open = parsed?.open ?? {};
    return {
      day: today,
      requests: parsed?.day === today ? (parsed.requests ?? 0) : 0,
      checked,
      open,
      sent: parsed?.day === today ? (parsed.sent ?? []) : [],
    };
  } catch {
    return { day: today, requests: 0, checked: {}, open: {}, sent: [] };
  }
}

/** One conversation in a run: the range asked for, and the latest answer. */
interface Target {
  id: string;
  /** `"lastSeq:lastRev"`; empty when the range ends below `W`: what follows is still to be checked. */
  mark: string;
  from: bigint;
  to: bigint;
  /** Requests left for answers the client was ahead of. */
  again: number;
  digest?: AuditDigest;
}

/**
 * A comparison, or why there is none: `behind` (not caught up), `ahead` (a held message is newer
 * than the answer), `gone` (nothing of the range is above `H` any more: reset by a `/sync`, left,
 * or a large gap was skipped, the known open case above), `failed` (no answer).
 */
type Outcome = 'match' | 'differs' | 'behind' | 'ahead' | 'gone' | 'failed';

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
  /** Undecided: those of earlier runs, less what this run judges, plus its own. */
  const open = new Map(Object.entries(state.open));
  /** The same without what this run judged: what an aborted run leaves. */
  const openIfAborted = { ...state.open };
  let requests = 0;
  let checked = 0;
  let budgetExhausted = false;
  let retryAfterMs: number | undefined;
  /** No further request in this run: a budget is spent, or the node is below level 3. */
  let ended = false as boolean;
  /** A `/sync` for a first difference while caught up was awaited in this run (at most one). */
  let reconciled = false;
  const save = (value: AuditState): Promise<void> =>
    kv.set(STATE_KEY, JSON.stringify(value)).catch(() => undefined);

  /** The latest answer against the rows held now. */
  const compare = async (t: Target, digest: AuditDigest): Promise<Outcome> => {
    const c = engine.conversation(t.id);
    if (c === undefined || c.historyFrontier >= t.to) return 'gone';
    const to = digest.toSeq;
    if (
      c.seqWatermark < to ||
      c.revWatermark < digest.lastRev ||
      c.historyFrontier >= digest.fromSeq
    ) {
      return 'behind';
    }
    const held =
      to < digest.fromSeq
        ? []
        : (
            await engine.listMessages(t.id, {
              afterSeq: digest.fromSeq - 1n,
              limit: Number(to - digest.fromSeq + 1n),
            })
          ).filter((m) => m.seq <= to && m.seq >= c.visibleFromSeq);
    if (held.some((m) => m.rev > digest.lastRev)) return 'ahead';
    return auditDigest(held) === digest.digest ? 'match' : 'differs';
  };

  const failed = (error: unknown): Outcome => {
    deps.logger.warn('a loss audit request failed', { error });
    // The server's budget is spent (429), or the node is below level 3: every further request
    // would fail the same way, so the run asks nothing more and reports what it checked.
    if (isYankiApiError(error) && error.status === 429) budgetExhausted = ended = true;
    if (isYankiFeatureLevelError(error)) ended = true;
    return 'failed';
  };

  /**
   * Ask for the range and compare; again while the client is ahead of the answer and may ask. A
   * difference or an answer the client is ahead of leaves the conversation open until it is judged.
   */
  const ask = async (t: Target): Promise<Outcome> => {
    for (;;) {
      if (!ended && state.requests >= budget) budgetExhausted = ended = true;
      if (ended) return 'failed';
      state.requests += 1;
      requests += 1;
      let outcome: Outcome;
      try {
        t.digest = await api.auditDigest(t.id, t.from, t.to);
        outcome = await compare(t, t.digest);
      } catch (error) {
        if (isYankiApiError(error) && error.status === 429)
          retryAfterMs = error.retryAfterMs ?? REFUSED_PAUSE_MS;
        return failed(error);
      }
      if ((outcome === 'differs' || outcome === 'ahead') && !open.has(t.id)) {
        open.set(t.id, t.from.toString());
        openIfAborted[t.id] = t.from.toString();
        // Stored at once: the page may be closed before the run ends.
        await save({ ...state, checked: checkedBefore, open: openIfAborted });
      }
      if (outcome !== 'ahead' || t.again === 0) return outcome;
      t.again -= 1;
    }
  };

  const audit = async (t: Target): Promise<Outcome> => {
    const first = await ask(t);
    if (first !== 'behind' && first !== 'differs') return first;
    if (first === 'differs' && !reconciled) {
      // A difference where the client thought it had caught up. One cause is not a loss: a
      // visibility frontier the client has not read yet (removed and re-added without history
      // since its last /sync): the server leaves out what the client still holds, and only the
      // /sync row tells the client (applying it resets the conversation, "İstemcinin imleçleri"
      // rule 3). So the engine reconciles as it always does, then the usual fill follows. Once
      // per run: a later difference goes to the fill, and what lasts is judged after the loop.
      reconciled = true;
      await engine.reconcile();
    }
    // Behind, or a difference: the usual fill, then the same range once more.
    try {
      await engine.fillNow(t.id);
    } catch (error) {
      return failed(error);
    }
    return ask(t);
  };

  /** Differences that lasted through the second check, judged after the loop. */
  let lasting: Target[] = [];
  /**
   * The mismatches of this run: id and mark, empty while ranges after the mismatch are not judged.
   * They stay open until the completion report that counts them reached the server: the row of the
   * day has the number from nowhere else.
   */
  const found = new Map<string, string>();

  /** The range was judged. One that ends below `W` leaves what follows it open. */
  const settle = (t: Target, outcome: 'match' | 'gone' | 'differs'): void => {
    if (outcome === 'differs' && !found.has(t.id)) {
      checked += 1;
      found.set(t.id, '');
    }
    if (found.has(t.id)) found.set(t.id, t.mark);
    else if (t.mark === '') open.set(t.id, (t.to + 1n).toString());
    else {
      open.delete(t.id);
      if (outcome === 'gone') return;
      checked += 1;
      state.checked[t.id] = t.mark;
    }
  };

  const report = async (t: Target, digest: AuditDigest): Promise<void> => {
    deps.logger.warn('loss audit found a difference', { count: digest.count });
    const key = `${t.id}:${t.from.toString()}`;
    if (state.sent.includes(key)) return;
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
      .then(
        () => state.sent.push(key),
        () => undefined,
      );
  };

  const targets = engine
    .conversations()
    .filter((c) => c.synced)
    .sort((a, b) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0));
  /** The latest `Welcome` stopped announcing the audit during this run. */
  let withdrawn = false;
  /** The client stopped, or the latest `Welcome` no longer announces the audit. */
  const stopped = (): boolean => {
    if (!deps.announced()) withdrawn = true;
    return withdrawn || options.signal?.aborted === true;
  };

  /**
   * Audits a conversation: its newest range, or, when it is open or was judged up to `judged` in
   * this run, range by range up to `W`, until one is left for later.
   */
  const walk = async (row: StoredConversation | undefined, judged?: bigint): Promise<void> => {
    for (let c = row; c !== undefined && !ended && !stopped(); c = engine.conversation(c.id)) {
      const mark = `${c.lastSeq.toString()}:${c.lastRev.toString()}`;
      if (c.seqWatermark <= c.historyFrontier) {
        // Nothing held to compare.
        if (found.has(c.id)) found.set(c.id, mark);
        else {
          state.checked[c.id] = mark;
          open.delete(c.id);
        }
        return;
      }
      // An undecided conversation is asked for the range in question first, not for the newest:
      // 1,000 messages later that one would match without the row that may be missing.
      let start = c.seqWatermark - MAX_RANGE;
      const before = judged === undefined ? BigInt(open.get(c.id) ?? start) : judged + 1n;
      if (judged !== undefined || before < start) start = before;
      const from = [c.historyFrontier + 1n, c.visibleFromSeq, start].reduce((a, b) =>
        a > b ? a : b,
      );
      const newest = c.seqWatermark - from <= MAX_RANGE;
      const t: Target = {
        id: c.id,
        mark: newest ? mark : '',
        from,
        to: newest ? c.seqWatermark : from + MAX_RANGE,
        again: AGAIN,
      };
      const outcome = await audit(t);
      if (outcome === 'differs') lasting.push(t);
      if (outcome !== 'match' && outcome !== 'gone') return;
      settle(t, outcome);
      if (newest) return;
      judged = t.to;
    }
  };

  for (const c of targets) {
    if (ended || stopped()) break;
    const mark = `${c.lastSeq.toString()}:${c.lastRev.toString()}`;
    if (state.checked[c.id] !== mark || open.has(c.id)) await walk(c);
  }
  while (lasting.length > 0 && !stopped()) {
    if (!(await engine.reconcile())) {
      deps.logger.warn('loss audit differences left undecided: /sync failed', {
        count: lasting.length,
      });
      break;
    }
    const round = lasting;
    lasting = []; // what this round finds is judged after a /sync of its own
    for (const t of round) {
      if (t.digest === undefined) continue;
      let outcome = await compare(t, t.digest);
      // Stopped or withdrawn during the /sync or a report: nothing more is sent.
      if (stopped()) break;
      if (outcome === 'ahead' && t.again > 0) {
        t.again -= 1;
        outcome = await ask(t);
        if (outcome === 'differs') {
          lasting.push(t);
          continue;
        }
      }
      if (outcome !== 'match' && outcome !== 'gone' && outcome !== 'differs') continue;
      settle(t, outcome);
      if (outcome === 'differs') await report(t, t.digest);
      if (t.mark === '') await walk(engine.conversation(t.id), t.to);
    }
  }
  // A reconnect during the last conversation may have withdrawn it too.
  const aborted = stopped();
  if (aborted) {
    // Its counts are partial: the next run checks these conversations again and reports them.
    // A mismatch it sent stays open too, so the completion report counts it
    // (LossAuditOptions.signal).
    state.checked = checkedBefore;
    state.open = openIfAborted;
  } else {
    // An undecided conversation the user left does not keep the run open.
    state.open = Object.fromEntries(
      [...open].filter(([id]) => engine.conversation(id) !== undefined),
    );
    // Conversations the user left are not checked again.
    const present = new Set(targets.map((c) => c.id));
    for (const id of Object.keys(state.checked)) {
      if (!present.has(id)) Reflect.deleteProperty(state.checked, id);
    }
  }
  // As long as the conversation is open: a new difference after that is a report of its own.
  state.sent = state.sent.filter((key) => key.slice(0, key.indexOf(':')) in state.open);
  await save(state);
  const failedOperations = deps.failedOperations();
  const mismatches = found.size;
  let reported = false;
  if (!aborted && Object.keys(state.open).every((id) => found.get(id))) {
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
    if (reported && mismatches > 0) {
      for (const [id, mark] of found) state.checked[id] = mark;
      state.open = {};
      state.sent = [];
      await save(state);
    }
  }
  return {
    conversationsChecked: checked,
    mismatches,
    failedOperations,
    requests,
    budgetExhausted,
    retryAfterMs,
    reported,
    disabled: withdrawn,
  };
}
