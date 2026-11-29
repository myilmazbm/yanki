/** A fault the probe injects into its own client, to show once that its check fails when it should. */
export type ProbeFault = 'none' | 'drop-peer-message';

/** Parsed probe settings. The run secret is never part of this: it comes from the environment. */
export interface ProbeSettings {
  /** Folder of the cluster (holds `cluster.json`, format `yanki-cluster/1`). */
  clusterRoot: string;
  /** `yanki-cluster` executable, for `kill` and `start`. Required unless `--no-kill`. */
  clusterTool: string | undefined;
  /** Seeded user ordinals of the two users (`load-{k:D6}`). */
  users: readonly [number, number];
  /** Node indices the two users connect to first; must differ. */
  nodes: readonly [number, number];
  /** Messages each user sends into each conversation before and during the kill. */
  messages: number;
  /** Further messages each user sends into each conversation after the restart. */
  afterRestart: number;
  /** Pause between two rounds of sends. */
  intervalMs: number;
  /** Kill the first user's node in the middle and restart it. */
  kill: boolean;
  /** How long the clients get to converge once every send was made. */
  settleTimeoutMs: number;
  /** JSON report file (also written to stdout). */
  report: string | undefined;
  fault: ProbeFault;
  /** Passenger mode (the chaos driver's real clients); undefined for the two-user probe. */
  passengers: PassengerSettings | undefined;
}

/**
 * Passenger mode: `count` real clients in pairs, seeded users `userOffset ..`, first endpoints
 * spread over the nodes (`k mod n`), each pair chatting in its DM at `pairRate` messages per
 * second until the driver writes `stopFile`; they kill nothing and never rehome.
 */
export interface PassengerSettings {
  count: number;
  userOffset: number;
  /** Messages per second per pair (the two members alternate). */
  pairRate: number;
  /** The driver writes it at the end of its steady state plus settle, with its kills. */
  stopFile: string;
}

/** Usage problem; the message names the parameter, never a value. */
export class UsageError extends Error {
  override readonly name = 'UsageError';
}

export const USAGE = `Usage: yanki-chat-probe --cluster <dir> --cluster-tool <yanki-cluster.exe> [options]
       yanki-chat-probe --cluster <dir> --passengers <n> --stop-file <file> [options]

Drives the real @yanki/core chat client against the nodes of a local cluster that
'yanki-cluster up' brought up: two seeded users on different nodes, a DM and a group,
N sends each way, the first user's node killed in the middle and restarted; then each
user's local state is compared with the server's history.

  --cluster <dir>           cluster folder (cluster.json); default %LOCALAPPDATA%\\yanki-e2e\\e2e
  --cluster-tool <exe>      yanki-cluster executable (kill and start)
  --users <a,b>             seeded user ordinals (default 0,1)
  --nodes <i,j>             first node of each user (default 0,1)
  --messages <n>            sends per user and conversation before the restart (default 40)
  --after-restart <n>       sends per user and conversation after the restart (default 10)
  --interval-ms <n>         pause between rounds of sends (default 25)
  --settle-timeout-ms <n>   time to converge after the last send (default 60000)
  --no-kill                 no kill, no restart
  --fault drop-peer-message the first user's store silently loses one received message
                            (a deliberately broken client: the check must fail)
  --report <file>           write the JSON report there too

Passenger mode (started by 'yanki-cluster chaos --probe'):
  --passengers <n>          real clients in pairs (even, default 20); kill nothing, never rehome
  --user-offset <n>         first seeded user ordinal of the passengers (default 0)
  --pair-rate <msg/s>       messages per second per pair, members alternating (default 1)
  --stop-file <file>        the driver writes it (with its kills) when the run ends; then the
                            passengers converge and each store is compared with the server
  --fault drop-peer-message the first passenger's store silently loses one received message

Needs YANKILOAD_RUN_SECRET (the cluster's run secret) in the environment; it is never
printed. The report holds no secret, no user name, no address and no path.
Exit code: 0 passed, 1 a check failed, 2 usage, 3 invalid run (placement, cluster), 4 error.`;

/**
 * Reads the settings from arguments.
 *
 * @throws {UsageError} for a missing, unknown or malformed parameter.
 */
export function parseArgs(
  argv: readonly string[],
  env: Readonly<Record<string, string | undefined>>,
): ProbeSettings {
  const raw = new Map<string, string>();
  let kill = !argv.includes('--passengers');
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i] ?? '';
    if (!arg.startsWith('--')) {
      throw new UsageError(`Unexpected argument at position ${(i + 1).toString()} (not shown).`);
    }
    if (arg === '--no-kill') {
      kill = false;
      continue;
    }
    if (/pass(word|wd)|secret|token|cred/i.test(arg)) {
      throw new UsageError(`${arg} is not accepted: the run secret comes from the environment.`);
    }
    if (!KNOWN.has(arg)) throw new UsageError(`Unknown option ${arg}.`);
    const value = argv[i + 1];
    if (value === undefined || value.startsWith('--')) {
      throw new UsageError(`${arg} needs a value.`);
    }
    raw.set(arg, value);
    i++;
  }

  const localAppData = env.LOCALAPPDATA;
  const clusterRoot =
    raw.get('--cluster') ??
    (localAppData === undefined ? undefined : `${localAppData}\\yanki-e2e\\e2e`);
  if (clusterRoot === undefined) throw new UsageError('--cluster is required.');
  const clusterTool = raw.get('--cluster-tool');
  if (kill && clusterTool === undefined) {
    throw new UsageError('--cluster-tool is required for the kill (or pass --no-kill).');
  }
  const users = pair(raw.get('--users'), [0, 1], '--users');
  const nodes = pair(raw.get('--nodes'), [0, 1], '--nodes');
  if (users[0] === users[1]) throw new UsageError('--users must name two different users.');
  if (nodes[0] === nodes[1]) throw new UsageError('--nodes must name two different nodes.');
  const fault = raw.get('--fault') ?? 'none';
  if (fault !== 'none' && fault !== 'drop-peer-message') {
    throw new UsageError('--fault must be none or drop-peer-message.');
  }
  const messages = integer(raw.get('--messages'), 40, '--messages');
  if (messages < 2) throw new UsageError('--messages must be at least 2.');
  let passengers: PassengerSettings | undefined;
  if (raw.has('--passengers')) {
    const count = integer(raw.get('--passengers'), 20, '--passengers');
    if (count < 2 || count % 2 !== 0) {
      throw new UsageError('--passengers must be an even number of at least 2.');
    }
    const stopFile = raw.get('--stop-file');
    if (stopFile === undefined) throw new UsageError('--passengers needs --stop-file.');
    const rateText = raw.get('--pair-rate') ?? '1';
    if (!/^\d+(\.\d+)?$/.test(rateText) || Number.parseFloat(rateText) <= 0) {
      throw new UsageError('--pair-rate must be a positive number.');
    }
    passengers = {
      count,
      userOffset: integer(raw.get('--user-offset'), 0, '--user-offset'),
      pairRate: Number.parseFloat(rateText),
      stopFile,
    };
  }
  return {
    clusterRoot,
    clusterTool,
    users,
    nodes,
    messages,
    afterRestart: integer(raw.get('--after-restart'), 10, '--after-restart'),
    intervalMs: integer(raw.get('--interval-ms'), 25, '--interval-ms'),
    kill,
    settleTimeoutMs: integer(raw.get('--settle-timeout-ms'), 60_000, '--settle-timeout-ms'),
    report: raw.get('--report'),
    fault,
    passengers,
  };
}

const KNOWN: ReadonlySet<string> = new Set([
  '--cluster',
  '--cluster-tool',
  '--users',
  '--nodes',
  '--messages',
  '--after-restart',
  '--interval-ms',
  '--settle-timeout-ms',
  '--report',
  '--fault',
  '--passengers',
  '--user-offset',
  '--pair-rate',
  '--stop-file',
]);

function integer(text: string | undefined, fallback: number, flag: string): number {
  if (text === undefined) return fallback;
  if (!/^\d+$/.test(text)) throw new UsageError(`${flag} must be a whole number.`);
  return Number.parseInt(text, 10);
}

function pair(
  text: string | undefined,
  fallback: readonly [number, number],
  flag: string,
): readonly [number, number] {
  if (text === undefined) return fallback;
  const match = /^(\d+),(\d+)$/.exec(text);
  if (match === null) throw new UsageError(`${flag} must be two whole numbers, e.g. 0,1.`);
  return [Number.parseInt(match[1] ?? '', 10), Number.parseInt(match[2] ?? '', 10)];
}
