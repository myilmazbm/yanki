// Passenger mode (docs/load-tools.md, "Yolcular"): real @yanki/core clients that live through the
// chaos driver's kills. They chat in pairs, kill nothing and never rehome; when the driver writes
// the stop file each store is compared with the server's history.
import { existsSync, readFileSync } from 'node:fs';
import { createChatApi } from '@yanki/core';
import type { ChatApi } from '@yanki/core';
import type { PassengerSettings, ProbeSettings } from './args.js';
import { readCluster } from './cluster.js';
import {
  InvalidRun,
  keyOf,
  note,
  round,
  serverHistory,
  sleep,
  TimeoutError,
  userIdOf,
  waitFor,
} from './common.js';
import {
  checkConversation,
  checkSends,
  deriveSessionToken,
  failures,
  probeVersion,
  REPORT_FORMAT,
} from './probe.js';
import type { ConversationCheck, SendCheck } from './probe.js';
import { ProbeUser } from './user.js';

/** One kill of the driver's stop file. */
interface StopKill {
  number: number;
  node: number;
  utcMs: number;
  counted: boolean;
}

interface Pair {
  index: number;
  a: ProbeUser;
  b: ProbeUser;
  dm: string;
  baseline: bigint;
  truth: ChatApi;
  sent: Map<ProbeUser, string[]>;
}

/** Reads the driver's stop file; undefined while it is not there (or being replaced). */
function readStop(path: string): StopKill[] | undefined {
  if (!existsSync(path)) return undefined;
  try {
    const raw = JSON.parse(readFileSync(path, 'utf8')) as { format?: unknown; kills?: unknown };
    if (raw.format !== 'yanki-chaos-stop/1' || !Array.isArray(raw.kills)) return undefined;
    return (raw.kills as Record<string, unknown>[]).map((k) => ({
      number: Number(k.number),
      node: Number(k.node),
      utcMs: Number(k.utcMs),
      counted: k.counted === true,
    }));
  } catch {
    return undefined;
  }
}

/** Runs the passengers until the stop file appears, then checks them. */
export async function runPassengers(
  settings: ProbeSettings,
  options: PassengerSettings,
): Promise<{ report: Record<string, unknown>; passed: boolean }> {
  const startedAt = performance.now();
  const secret = process.env.YANKILOAD_RUN_SECRET ?? '';
  if (secret.length < 32) throw new InvalidRun('YANKILOAD_RUN_SECRET is not set');
  const cluster = readCluster(settings.clusterRoot);
  if (cluster.nodes.some((node) => node.state !== 'running')) {
    throw new InvalidRun('a node of the cluster is not running');
  }
  if (options.userOffset + options.count > cluster.users) {
    throw new InvalidRun('the passengers need more seeded users than the cluster has');
  }

  const n = cluster.nodes.length;
  const users: ProbeUser[] = [];
  for (let k = 0; k < options.count; k++) {
    const token = deriveSessionToken(secret, options.userOffset + k);
    const firstNode = k % n;
    users.push(
      new ProbeUser({
        role: `p${k.toString()}`,
        token,
        userId: await userIdOf(cluster.nodes[firstNode]?.httpUrl ?? '', token),
        cluster,
        firstNode,
        dropPeerMessage: k === 0 && settings.fault === 'drop-peer-message',
      }),
    );
  }

  const reasons: string[] = [];
  const report: Record<string, unknown> = {
    format: REPORT_FORMAT,
    probeVersion,
    mode: 'passengers',
    verdict: 'failed',
    reasons,
    config: {
      passengers: options.count,
      pairs: options.count / 2,
      pairRatePerSecond: options.pairRate,
      nodes: n,
      fault: settings.fault,
    },
  };

  const pairs: Pair[] = [];
  let stopped = false;
  let kills: StopKill[] = [];
  try {
    // 1. Connect, each passenger on its first node (k mod n).
    for (const user of users) await user.client.start();
    await waitFor(
      'every passenger welcomed',
      () => users.every((u) => u.client.ws.state === 'open'),
      60_000,
    );
    for (const user of users) {
      if (user.node !== user.options.firstNode) {
        throw new InvalidRun(
          `passenger ${user.role} landed on node ${user.node.toString()}, not ${user.options.firstNode.toString()}`,
        );
      }
    }

    // 2. Each pair's DM (it may exist from the seed: the comparison starts at its last seq now).
    for (let i = 0; i < options.count / 2; i++) {
      const a = users[2 * i];
      const b = users[2 * i + 1];
      if (a === undefined || b === undefined) break;
      const dm = await a.client.createDm(b.userId);
      pairs.push({
        index: i,
        a,
        b,
        dm: dm.conversation.id,
        baseline: dm.conversation.lastSeq,
        truth: createChatApi({
          baseUrl: cluster.nodes[0]?.httpUrl ?? '',
          fetch,
          getToken: () => Promise.resolve(a.options.token),
        }),
        sent: new Map([
          [a, []],
          [b, []],
        ]),
      });
    }
    await waitFor(
      'every second member learning its DM',
      () => pairs.every((p) => p.b.client.engine.conversation(p.dm)?.synced === true),
      60_000,
    );
    for (const pair of pairs) {
      pair.a.armFault(pair.dm);
      pair.b.armFault(pair.dm);
    }
    note(
      `${users.length.toString()} passengers in ${pairs.length.toString()} pairs; chatting until the stop file`,
    );

    // 3. Chat until the driver's stop file: members alternate, one send every 1/rate s per pair.
    const periodMs = 1000 / options.pairRate;
    const chat = async (pair: Pair): Promise<void> => {
      // Pairs start spread over one period so their sends do not line up.
      await sleep(periodMs * (pair.index / Math.max(1, pairs.length)));
      for (let turn = 0; !stopped; turn++) {
        const sender = turn % 2 === 0 ? pair.a : pair.b;
        const id = await sender.client.send(
          pair.dm,
          `chat-probe passenger ${pair.index.toString()} ${turn.toString()}`,
        );
        pair.sent.get(sender)?.push(id);
        await sleep(periodMs);
      }
    };
    const loops = pairs.map((pair) => chat(pair));
    for (;;) {
      const stop = readStop(options.stopFile);
      if (stop !== undefined) {
        kills = stop;
        break;
      }
      await sleep(250);
    }
    stopped = true;
    await Promise.all(loops);
    const lastSendAt = performance.now();

    // 4. Converge: every send acknowledged, every client idle, every DM watermark at the server's last seq.
    let serverLast = new Map<string, bigint>();
    let lastTruthAt = 0;
    const converged = async (): Promise<boolean> => {
      if (users.some((u) => u.client.outbox.list().length > 0)) return false;
      if (users.some((u) => !u.client.engine.idle)) return false;
      if (performance.now() - lastTruthAt > 1_000) {
        lastTruthAt = performance.now();
        const next = new Map<string, bigint>();
        for (const pair of pairs) {
          const row = (await pair.truth.sync()).conversations.find((c) => c.id === pair.dm);
          if (row !== undefined) next.set(pair.dm, row.lastSeq);
        }
        serverLast = next;
      }
      return pairs.every((pair) =>
        [pair.a, pair.b].every((u) => {
          const row = u.client.engine.conversation(pair.dm);
          const last = serverLast.get(pair.dm);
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
      await waitFor('convergence', converged, settings.settleTimeoutMs, 200);
      report.convergedAfterStopMs = round(performance.now() - lastSendAt);
    } catch (error) {
      if (!(error instanceof TimeoutError)) throw error;
      reasons.push(`no convergence within ${settings.settleTimeoutMs.toString()} ms of the stop`);
    }

    // 5. Each passenger's store of its DM against the server's history; the kills it was on the victim.
    const clients: Record<string, unknown>[] = [];
    let rateLimited = 0;
    for (const pair of pairs) {
      const server = (await serverHistory(pair.truth, pair.dm, pair.baseline)).map(keyOf);
      const ours = new Set([...pair.sent.values()].flat());
      const foreign = server.filter((m) => !ours.has(m.clientMsgId)).length;
      if (foreign > 0) {
        reasons.push(
          `pair ${pair.index.toString()}: ${foreign.toString()} message(s) the pair did not send`,
        );
      }
      for (const user of [pair.a, pair.b]) {
        const local = (await user.storedAbove(pair.dm, pair.baseline)).map(keyOf);
        const row = user.client.engine.conversation(pair.dm);
        const state: ConversationCheck = checkConversation({
          baseline: pair.baseline,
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
        const sends: SendCheck = checkSends(
          pair.sent.get(user) ?? [],
          user.userId,
          server,
          user.resolved,
        );
        reasons.push(...failures(user.role, 'dm', state, sends));
        const outboxLeft = user.client.outbox.list().length;
        if (outboxLeft > 0)
          reasons.push(`${user.role}: ${outboxLeft.toString()} outbox entr(ies) left`);
        rateLimited += user.rateLimited;
        clients.push({
          passenger: user.role,
          pair: pair.index,
          firstNode: user.options.firstNode,
          welcomes: user.welcomes.length,
          reconnects: user.reconnects,
          onVictimAtKills: kills.filter((k) => user.wasOn(k.node, k.utcMs)).map((k) => k.number),
          rateLimited: user.rateLimited,
          engineErrors: user.engineErrors,
          outboxLeft,
          droppedByFault: user.droppedByFault,
          state,
          sends,
        });
      }
    }
    report.kills = kills.map((k) => ({
      number: k.number,
      node: k.node,
      counted: k.counted,
      passengersOnVictim: users.filter((u) => u.wasOn(k.node, k.utcMs)).length,
    }));
    report.rateLimited = rateLimited;
    report.clients = clients;
  } finally {
    stopped = true;
    for (const user of users) user.client.stop();
  }

  report.durationMs = round(performance.now() - startedAt);
  const passed = reasons.length === 0;
  report.verdict = passed ? 'passed' : 'failed';
  return { report, passed };
}
