// yanki-chat-probe: the real @yanki/core chat client against real nodes (docs/client-core.md,
// "chat-probe"). Lab tool of m2-e2e, not a product.
import { writeFileSync } from 'node:fs';
import { createChatApi } from '@yanki/core';
import type { ChatApi, ChatMessageRecord } from '@yanki/core';
import { parseArgs, USAGE, UsageError } from './args.js';
import type { ProbeSettings } from './args.js';
import { readCluster, runClusterTool } from './cluster.js';
import type { Cluster } from './cluster.js';
import {
  checkConversation,
  checkSends,
  deriveSessionToken,
  failures,
  probeVersion,
  REPORT_FORMAT,
} from './probe.js';
import type { ConversationCheck, MessageKey, SendCheck } from './probe.js';
import { ProbeUser } from './user.js';

const EXIT_PASSED = 0;
const EXIT_FAILED = 1;
const EXIT_USAGE = 2;
const EXIT_INVALID = 3;
const EXIT_ERROR = 4;

/** A run that cannot give a verdict (placement, cluster state); exit 3. */
class InvalidRun extends Error {
  override readonly name = 'InvalidRun';
}

function note(message: string): void {
  process.stderr.write(`chat-probe: ${message}\n`);
}

function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

async function waitFor(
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

class TimeoutError extends Error {
  override readonly name = 'TimeoutError';
}

function round(ms: number): number {
  return Math.round(ms);
}

/** `userId` of a session token, from the server (`GET /api/v1/auth/session`). */
async function userIdOf(httpUrl: string, token: string): Promise<string> {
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
async function serverHistory(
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

const keyOf = (m: ChatMessageRecord): MessageKey => ({
  seq: m.seq,
  id: m.id,
  senderId: m.senderId,
  clientMsgId: m.clientMsgId,
});

interface ConversationUnderTest {
  label: 'dm' | 'group';
  id: string;
  baseline: bigint;
}

interface UserReport {
  firstNode: number;
  welcomes: number;
  reconnects: number;
  rateLimited: number;
  engineErrors: number;
  outboxLeft: number;
  droppedByFault: number;
  conversations: Record<string, { state: ConversationCheck; sends: SendCheck }>;
}

async function run(settings: ProbeSettings): Promise<number> {
  const startedAt = performance.now();
  const secret = process.env.YANKILOAD_RUN_SECRET ?? '';
  if (secret.length < 32) {
    throw new UsageError(
      'YANKILOAD_RUN_SECRET must hold the cluster run secret (>= 32 characters).',
    );
  }
  const cluster: Cluster = readCluster(settings.clusterRoot);
  for (const index of settings.nodes) {
    if (cluster.nodes[index]?.state !== 'running') {
      throw new InvalidRun(`node ${index.toString()} is not running`);
    }
  }
  for (const ordinal of settings.users) {
    if (ordinal >= cluster.users) throw new InvalidRun(`user ${ordinal.toString()} is not seeded`);
  }
  const roles = ['a', 'b'] as const;
  const users: ProbeUser[] = [];
  for (const [i, role] of roles.entries()) {
    const token = deriveSessionToken(secret, settings.users[i] ?? 0);
    const firstNode = settings.nodes[i] ?? 0;
    const httpUrl = cluster.nodes[firstNode]?.httpUrl ?? '';
    users.push(
      new ProbeUser({
        role,
        token,
        userId: await userIdOf(httpUrl, token),
        cluster,
        firstNode,
        dropPeerMessage: role === 'a' && settings.fault === 'drop-peer-message',
      }),
    );
  }
  const [a, b] = users as [ProbeUser, ProbeUser];
  const survivor = cluster.nodes[settings.nodes[1]]?.httpUrl ?? '';
  // The server's view: the second user's node is never killed.
  const truth = createChatApi({
    baseUrl: survivor,
    fetch,
    getToken: () => Promise.resolve(a.options.token),
  });

  const reasons: string[] = [];
  const report: Record<string, unknown> = {
    format: REPORT_FORMAT,
    probeVersion,
    verdict: 'failed',
    reasons,
    config: {
      nodes: cluster.nodes.length,
      messagesPerUserAndConversation: settings.messages,
      afterRestart: settings.afterRestart,
      intervalMs: settings.intervalMs,
      kill: settings.kill,
      fault: settings.fault,
    },
  };

  try {
    // 1. Connect, each user on its own node.
    for (const user of users) await user.client.start();
    await waitFor('both Welcomes', () => users.every((u) => u.client.ws.state === 'open'), 30_000);
    for (const user of users) {
      if (user.node !== user.options.firstNode) {
        throw new InvalidRun(
          `user ${user.role} landed on node ${user.node.toString()}, not ${user.options.firstNode.toString()}`,
        );
      }
    }
    report.placement = { a: a.node, b: b.node };

    // 2. The conversations: the DM of the two (it may exist from the seed) and a new group.
    const dm = await a.client.createDm(b.userId);
    const group = await a.client.createGroup([b.userId], 'chat-probe');
    const conversations: ConversationUnderTest[] = [
      { label: 'dm', id: dm.conversation.id, baseline: dm.conversation.lastSeq },
      { label: 'group', id: group.conversation.id, baseline: group.conversation.lastSeq },
    ];
    const learnMs = await waitFor(
      'the second user learning both conversations',
      () => conversations.every((c) => b.client.engine.conversation(c.id)?.synced === true),
      30_000,
    );
    report.setup = { dmExisted: !dm.created, secondUserLearnedMs: round(learnMs) };

    // 3. Sends, the kill in the middle, the restart, more sends.
    const sent = new Map<string, string[]>();
    const sentKey = (user: ProbeUser, c: ConversationUnderTest): string =>
      `${user.role}/${c.label}`;
    let rounds = 0;
    const sendRound = async (): Promise<void> => {
      const pending: Promise<void>[] = [];
      for (const user of users) {
        for (const c of conversations) {
          const body = `chat-probe ${user.role} ${c.label} ${rounds.toString()}`;
          pending.push(
            user.client.send(c.id, body).then((clientMsgId) => {
              const list = sent.get(sentKey(user, c)) ?? [];
              list.push(clientMsgId);
              sent.set(sentKey(user, c), list);
            }),
          );
        }
      }
      // Durable in the outbox, in send order per conversation, before the next round starts.
      await Promise.all(pending);
      rounds++;
      await sleep(settings.intervalMs);
    };

    const killAt = Math.floor(settings.messages / 2);
    const killNode = a.options.firstNode;
    let killStarted = 0;
    let killDone: Promise<{ code: number; ms: number }> | undefined;
    let killReport: Record<string, unknown> | undefined;
    // What was still to do when the killed node had exited: user a's outbox depth and the rounds sent after it.
    let outboxAtKillExit = 0;
    let roundsAtKillExit = 0;
    for (let i = 0; i < settings.messages; i++) {
      if (settings.kill && i === killAt) {
        a.armFault();
        killStarted = performance.now();
        note(`killing node ${killNode.toString()} after ${i.toString()} rounds`);
        killDone = runClusterTool(settings.clusterTool ?? '', cluster.root, 'kill', killNode).then(
          (result) => {
            outboxAtKillExit = a.client.outbox.list().length;
            roundsAtKillExit = rounds;
            return result;
          },
        );
      }
      if (!settings.kill && i === killAt) a.armFault();
      await sendRound();
    }
    const roundsBeforeRestart = rounds;

    if (settings.kill && killDone !== undefined) {
      const killed = await killDone;
      if (killed.code !== 0) throw new InvalidRun('yanki-cluster kill failed');
      const roundsAfterKillExit = roundsBeforeRestart - roundsAtKillExit;
      if (outboxAtKillExit === 0 && roundsAfterKillExit === 0) {
        // The node died after both users had finished sending: resume with pending work was not exercised.
        throw new InvalidRun(
          `the kill exited after the last send (${round(killed.ms).toString()} ms): nothing was pending`,
        );
      }
      const reconnectMs = await waitFor(
        `user a's reconnect to another node`,
        () => a.welcomes.some((w) => w.at > killStarted) && a.client.ws.state === 'open',
        60_000,
      );
      const welcome = a.welcomes.find((w) => w.at > killStarted);
      note(`restarting node ${killNode.toString()}`);
      const started = await runClusterTool(
        settings.clusterTool ?? '',
        cluster.root,
        'start',
        killNode,
      );
      if (started.code !== 0) throw new InvalidRun('yanki-cluster start failed');
      killReport = {
        node: killNode,
        afterRounds: killAt,
        exitedMs: round(killed.ms),
        outboxAtKillExit,
        roundsAfterKillExit,
        resumedOnNode: welcome?.node ?? -1,
        welcomeAfterKillMs: welcome === undefined ? null : round(welcome.at - killStarted),
        reconnectObservedMs: round(reconnectMs),
        restartMs: round(started.ms),
      };
      if (welcome?.node === killNode) {
        reasons.push('user a resumed on the killed node');
      }
    }
    for (let i = 0; i < settings.afterRestart; i++) await sendRound();
    const lastSendAt = performance.now();

    // 4. Converge: every send acknowledged, every client idle, every watermark at the server's last seq.
    let serverLast = new Map<string, bigint>();
    let lastTruthAt = 0;
    // When each condition first held, after the last send (diagnosis of a slow convergence).
    const phases: Record<string, number> = {};
    const mark = (phase: string): void => {
      phases[phase] ??= round(performance.now() - lastSendAt);
    };
    report.convergencePhasesMs = phases;
    const converged = async (): Promise<boolean> => {
      if (users.some((u) => u.client.outbox.list().length > 0)) return false;
      mark('outboxesEmpty');
      if (users.some((u) => !u.client.engine.idle)) return false;
      mark('enginesIdle');
      if (performance.now() - lastTruthAt > 1_000) {
        lastTruthAt = performance.now();
        const rows = (await truth.sync()).conversations;
        serverLast = new Map(rows.map((row) => [row.id, row.lastSeq]));
      }
      return users.every((u) =>
        conversations.every((c) => {
          const row = u.client.engine.conversation(c.id);
          const last = serverLast.get(c.id);
          return (
            row?.synced === true &&
            last !== undefined &&
            row.seqWatermark >= last &&
            row.seqApplied.length === 0
          );
        }),
      );
    };
    try {
      const settleMs = await waitFor('convergence', converged, settings.settleTimeoutMs, 200);
      report.convergedAfterLastSendMs = round(performance.now() - lastSendAt);
      report.convergenceWaitMs = round(settleMs);
    } catch (error) {
      if (!(error instanceof TimeoutError)) throw error;
      reasons.push(`no convergence within ${settings.settleTimeoutMs.toString()} ms`);
    }

    if (killReport !== undefined) {
      // The replay of the resumed connection may complete after the reconnect was observed.
      const replay = a.replayCompletes.find((t) => t > killStarted);
      killReport.replayCompleteAfterKillMs =
        replay === undefined ? null : round(replay - killStarted);
      report.kill = killReport;
    }

    // 5. The check: each user's local state against the server's history.
    const perUser: Record<string, UserReport> = {};
    for (const user of users) {
      const entry: UserReport = {
        firstNode: user.options.firstNode,
        welcomes: user.welcomes.length,
        reconnects: user.reconnects,
        rateLimited: user.rateLimited,
        engineErrors: user.engineErrors,
        outboxLeft: user.client.outbox.list().length,
        droppedByFault: user.droppedByFault,
        conversations: {},
      };
      if (entry.outboxLeft > 0) {
        reasons.push(`${user.role}: ${entry.outboxLeft.toString()} outbox entr(ies) left`);
      }
      for (const c of conversations) {
        const server = (await serverHistory(truth, c.id, c.baseline)).map(keyOf);
        const local = (await user.storedAbove(c.id, c.baseline)).map(keyOf);
        const row = user.client.engine.conversation(c.id);
        const state = checkConversation({
          baseline: c.baseline,
          server,
          local,
          cursor:
            row === undefined
              ? undefined
              : {
                  synced: row.synced,
                  lastSeq: row.lastSeq,
                  seqWatermark: row.seqWatermark,
                  appliedSpans: row.seqApplied.length,
                },
        });
        const sends = checkSends(
          sent.get(sentKey(user, c)) ?? [],
          user.userId,
          server,
          user.resolved,
        );
        entry.conversations[c.label] = { state, sends };
        reasons.push(...failures(user.role, c.label, state, sends));
      }
      perUser[user.role] = entry;
    }
    // Only the probe writes into these conversations: anything else above the baselines is foreign.
    const ours = new Set([...sent.values()].flat());
    let foreign = 0;
    for (const c of conversations) {
      for (const m of await serverHistory(truth, c.id, c.baseline)) {
        if (!ours.has(m.clientMsgId)) foreign++;
      }
    }
    if (foreign > 0)
      reasons.push(`${foreign.toString()} message(s) on the server the probe did not send`);
    report.foreignMessages = foreign;
    report.users = perUser;
    report.rounds = rounds;
  } finally {
    for (const user of users) user.client.stop();
  }

  report.durationMs = round(performance.now() - startedAt);
  const passed = reasons.length === 0;
  report.verdict = passed ? 'passed' : 'failed';
  emit(report, settings);
  return passed ? EXIT_PASSED : EXIT_FAILED;
}

/** An error text for the report: no local path, no address. */
function scrub(text: string): string {
  return text
    .replace(/[a-z][a-z0-9+.-]*:\/\/[^\s'"]+/gi, '<url>')
    .replace(/(?:[A-Za-z]:)?[\\/][^\s'"]*[\\/][^\s'"]*/g, '<path>');
}

function emit(report: Record<string, unknown>, settings: ProbeSettings): void {
  const text = `${JSON.stringify(report, (_key, value: unknown) => (typeof value === 'bigint' ? value.toString() : value), 2)}\n`;
  process.stdout.write(text);
  if (settings.report !== undefined) writeFileSync(settings.report, text, 'utf8');
}

async function main(): Promise<number> {
  let settings: ProbeSettings;
  try {
    settings = parseArgs(process.argv.slice(2), process.env);
  } catch (error) {
    if (error instanceof UsageError) {
      console.error(`${error.message}\n\n${USAGE}`);
      return EXIT_USAGE;
    }
    throw error;
  }
  try {
    return await run(settings);
  } catch (error) {
    if (error instanceof UsageError) {
      console.error(error.message);
      return EXIT_USAGE;
    }
    const invalid = error instanceof InvalidRun;
    const report = {
      format: REPORT_FORMAT,
      probeVersion,
      verdict: invalid ? 'invalid' : 'error',
      reasons: [scrub(error instanceof Error ? `${error.name}: ${error.message}` : String(error))],
    };
    emit(report, settings);
    return invalid ? EXIT_INVALID : EXIT_ERROR;
  }
}

process.exitCode = await main();
