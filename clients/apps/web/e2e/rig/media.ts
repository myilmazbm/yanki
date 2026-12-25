// The media part of a run (m5-e2e-rig): the official LiveKit server as a plain child process bound
// to 127.0.0.1 only, and a node configured as an installation would be against it (the media node
// by name, its key through the product's own command, LiveKit's webhook pointed at the node, the
// call jobs running, the browser reaching LiveKit only through the node's signalling proxy).
//
// Started only when a flow asks for it, once per run (`mediaRig`): the other flows never pay for
// it. Everything is recorded in the run's state before it is created, and `stopMedia` (called by
// `cleanUp` on every exit path: teardown, watchdog, the next run's sweep) stops it by process id
// and again by the command line that carries the run's folder (rig/run-state.ts).
//
// The run's LiveKit key and secret are made here, handed to LiveKit in its environment, to the
// node's key store on the set-key command's standard input, and written once into the run's own
// folder (outside the checkout, removed with the run, never copied to the results) for the rig's
// own room-service reads (`liveKitRooms`); never into a log or an output. Plain Node (type stripping), no Playwright: the desktop harness can use it too.
import { spawn } from 'node:child_process';
import { createHash, createHmac, randomBytes } from 'node:crypto';
import { createSocket } from 'node:dgram';
import {
  closeSync,
  createReadStream,
  existsSync,
  mkdirSync,
  openSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from 'node:fs';
import { createServer } from 'node:http';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { repoRoot } from './paths.ts';
import { RIG_USERS } from './rig-info.ts';
import { interrupt, waitForExit } from './console.ts';
import {
  isAlive,
  killNode,
  MEDIA_LIVEKIT_FOLDER,
  MEDIA_NODE_FOLDER,
  readState,
  run,
  stopMedia,
  updateState,
} from './run-state.ts';
import {
  createSecondDatabase,
  DATABASE,
  freePort,
  nodeArguments,
  nodeEnvironment,
  seed,
  serverPrograms,
  startNodeWithConsole,
} from './server.ts';
import type { NodeSpec } from './server.ts';

/** The path of the verified `livekit-server.exe` (rig/fetch-livekit.ps1 makes it). */
export const LIVEKIT_VARIABLE = 'YANKIE2E_LIVEKIT';

/** The media node's name in the node's configuration (`Yanki:Media:Nodes:0:Name`). */
export const MEDIA_NODE_NAME = 'media-1';

/** The media node's database on the run's instance, and the suffix of its folders. */
const MEDIA_DATABASE = `${DATABASE}_media`;
const MEDIA_FOLDERS = MEDIA_NODE_FOLDER.slice('node'.length);
/** The run folder's record of the media part (its addresses, or why it could not start). */
const MEDIA_FILE = 'media.json';
/** The run's key pair for the rig's room-service reads, in LiveKit's folder of the run. */
const KEYS_FILE = 'room-service.json';
/** Held by the one caller that starts the media part (created exclusively, removed after). */
const MEDIA_LOCK = 'media.lock';
/** How long a second caller waits for the first one's start before it gives up. */
const MEDIA_WAIT_MS = 180_000;

/** What a flow gets: the media node's origin, or why the media part could not start. */
export type MediaRigInfo =
  | {
      /** The node with real media, its `PublicUrl`. */
      readonly nodeUrl: string;
      /** LiveKit's own HTTP and signalling address (loopback); browsers never use it. */
      readonly liveKitUrl: string;
      readonly liveKitPid: number;
    }
  | { readonly error: string };

/**
 * Why the media flows cannot run here, or null when they can: the variable unset is a skip (one
 * line says so); set to a missing file is a failure of the flow that asks (`mediaRig`).
 */
export function mediaSkipReason(): string | null {
  const binary = process.env[LIVEKIT_VARIABLE] ?? '';
  return binary === ''
    ? `${LIVEKIT_VARIABLE} is not set: the flows with real media are skipped (e2e/README.md, "Gerçek medya")`
    : null;
}

/** The SHA-256 of a file, lower-case hex. */
async function sha256Of(path: string): Promise<string> {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(path)) hash.update(chunk as Buffer);
  return hash.digest('hex');
}

/**
 * The binary's digest against the one rig/fetch-livekit.ps1 wrote beside it after verifying the
 * release archive (`livekit-server.exe.sha256`): a binary without that file, or whose bytes changed
 * since, is refused. The version check alone would take any file that prints the right version.
 */
export async function verifyDigest(binary: string): Promise<void> {
  const recorded = `${binary}.sha256`;
  if (!existsSync(recorded))
    throw new Error(
      `${LIVEKIT_VARIABLE} has no ${recorded}: put the binary there with rig/fetch-livekit.ps1 (e2e/README.md, "Gerçek medya")`,
    );
  const want = readFileSync(recorded, 'utf8').trim().toLowerCase();
  const actual = await sha256Of(binary);
  if (want !== actual)
    throw new Error(
      `${LIVEKIT_VARIABLE} does not match the digest rig/fetch-livekit.ps1 recorded (${want}): got ${actual}`,
    );
}

/** The version deploy/livekit/Get-LiveKit.ps1 pins (its default `-Version`): the one pin. */
export function pinnedLiveKitVersion(): string {
  const script = readFileSync(join(repoRoot, 'deploy', 'livekit', 'Get-LiveKit.ps1'), 'utf8');
  const match = /\[string\]\s*\$Version\s*=\s*'([0-9.]+)'/.exec(script);
  if (match?.[1] === undefined) throw new Error('deploy/livekit/Get-LiveKit.ps1 pins no version');
  return match[1];
}

/** A free UDP port on loopback (LiveKit's media port). */
function freeUdpPort(): Promise<number> {
  return new Promise((resolve, reject) => {
    const socket = createSocket('udp4');
    socket.on('error', reject);
    socket.bind(0, '127.0.0.1', () => {
      const { port } = socket.address();
      socket.close(() => {
        resolve(port);
      });
    });
  });
}

/**
 * LiveKit's configuration (docs/spike-media.md section 1): every listener on 127.0.0.1, ICE/TCP
 * off (it takes no address and would listen on every interface), TURN off, the webhook to the node,
 * the installation's room rules. The keys are not in it (`LIVEKIT_KEYS`). Nothing asks an outside
 * service for an address: LiveKit itself does not (`node_ip` set, `use_external_ip: false`), and
 * `stun_servers` is what it tells the joining pages to ask; left out, with TURN off, that is a list
 * of public STUN servers (LiveKit 1.14.0, `iceServersForParticipant`). It names a loopback address
 * nobody answers at: 127.0.0.2, with the run's own media port number. Not the media address itself:
 * Chromium takes everything from a STUN server's address for STUN answers, and no call connects (tried).
 * No page gets a candidate from it; the media runs between host candidates, as before.
 * rig/ice-guard.ts fails a flow whose page holds any other server.
 */
function liveKitConfig(spec: {
  port: number;
  udpPort: number;
  apiKey: string;
  webhook: string;
}): string {
  return [
    `port: ${String(spec.port)}`,
    'bind_addresses:',
    '  - 127.0.0.1',
    'rtc:',
    `  udp_port: ${String(spec.udpPort)}`,
    '  tcp_port: 0',
    '  node_ip: 127.0.0.1',
    '  use_external_ip: false',
    '  enable_loopback_candidate: true',
    '  stun_servers:',
    `    - 127.0.0.2:${String(spec.udpPort)}`,
    '  ips:',
    '    includes:',
    '      - 127.0.0.1/32',
    'turn:',
    '  enabled: false',
    'webhook:',
    `  api_key: ${spec.apiKey}`,
    '  urls:',
    `    - ${spec.webhook}`,
    ...installationRules(),
    'logging:',
    '  level: info',
    '',
  ].join('\n');
}

/**
 * The installation's own room rules, as deploy/livekit/livekit.yaml writes them (its `room` and
 * `token_revocation` blocks, comments left out): rooms only the product creates (`auto_create:
 * false`), the room timers, the token revocation. Without them the rig's LiveKit ran on its
 * defaults (a client's join made a room the product had not, a room lived five minutes), and a
 * flow about the media server's restart or a room's end would not see what an installation does
 * (m5-e2e-calls).
 */
export function installationRules(): string[] {
  const text = readFileSync(join(repoRoot, 'deploy', 'livekit', 'livekit.yaml'), 'utf8');
  const kept: string[] = [];
  let inside = false;
  for (const line of text.split(/\r?\n/)) {
    // A line at the margin (a key or a comment) starts or ends a block.
    if (/^\S/.test(line)) inside = /^(room|token_revocation):/.test(line);
    if (inside && line.trim() !== '' && !line.trim().startsWith('#')) kept.push(line);
  }
  if (!kept.some((line) => line.startsWith('room:')))
    throw new Error('deploy/livekit/livekit.yaml has no room block');
  return kept;
}

export { stopMedia };

/** The sockets `pid` listens on (TCP) or holds (UDP), as `TCP 127.0.0.1:7880` lines (netstat). */
export async function socketsOf(pid: number): Promise<string[]> {
  const found: string[] = [];
  for (const protocol of ['TCP', 'UDP', 'TCPv6', 'UDPv6']) {
    const { output } = await run('netstat', ['-ano', '-p', protocol], { timeoutMs: 30_000 });
    for (const line of output.split(/\r?\n/)) {
      const columns = line.trim().split(/\s+/);
      if (
        columns.at(-1) !== String(pid) ||
        (!columns[0]?.startsWith('TCP') && !columns[0]?.startsWith('UDP'))
      )
        continue;
      if (columns[0].startsWith('TCP') && columns[3] !== 'LISTENING') continue;
      found.push(`${columns[0]} ${columns[1] ?? '?'}`);
    }
  }
  return [...new Set(found)];
}

/** Sockets of `pid` that are not on loopback (an empty list is the only good answer). */
export async function nonLoopbackSockets(pid: number): Promise<string[]> {
  return (await socketsOf(pid)).filter((socket) => !/ (127\.0\.0\.1|\[::1\]):\d+$/.test(socket));
}

/** The media node's folders and process key (`rig/server.ts`). */
function mediaNodeSpec(
  base: { runDir: string; instance: string; webDir: string },
  port: number,
  liveKitPort: number,
): NodeSpec {
  return {
    ...base,
    port,
    database: MEDIA_DATABASE,
    pidKey: 'mediaNodePid',
    folderSuffix: MEDIA_FOLDERS,
    settings: [
      `Yanki:Files:ShareUnc=${join(base.runDir, `share${MEDIA_FOLDERS}`)}`,
      'Yanki:Files:ScanWithAmsi=false',
      'Yanki:Node:Id=e2e-media-node',
      `Yanki:Media:Nodes:0:Name=${MEDIA_NODE_NAME}`,
      `Yanki:Media:Nodes:0:Url=http://127.0.0.1:${String(liveKitPort)}`,
      // The key ring in SQL, protected with DPAPI-NG to this account: the media node's key is a
      // protected cluster secret (IMediaNodeKeyStore), as on an installation (there: the nodes'
      // group).
      'Yanki:Identity:KeyRing:ProtectionDescriptor=LOCAL=user',
      // Windows sign-in off: whatever opens this node's pages (the desktop harness's shell, a
      // browser with a window) is never challenged for the machine user's identity. The flows'
      // own browsers never reach the challenge either way (flows/fixtures.ts).
      'Yanki:Identity:Negotiate:Enabled=false',
    ],
  };
}

/** The node's `serve` arguments without the verb and without `--urls <url>`. */
function withoutServeAndUrls(args: readonly string[]): string[] {
  const kept: string[] = [];
  for (let i = 0; i < args.length; i += 1) {
    if (args[i] === 'serve') continue;
    if (args[i] === '--urls') {
      i += 1;
      continue;
    }
    kept.push(args[i] ?? '');
  }
  return kept;
}

/**
 * Whether this process runs as an elevated local administrator: the product's own check
 * (`AdminCommand.IsElevatedLocalAdministrator`, `WindowsPrincipal.IsInRole(Administrator)`, which a
 * filtered UAC token fails), asked of Windows PowerShell. A GitHub-hosted Windows runner is; a
 * developer's ordinary shell is not. Any failure to ask counts as not elevated.
 */
async function isElevatedAdministrator(): Promise<boolean> {
  try {
    const { code, output } = await run(
      'powershell.exe',
      [
        '-NoProfile',
        '-NonInteractive',
        '-Command',
        '[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)',
      ],
      { timeoutMs: 60_000 },
    );
    return code === 0 && output.trim() === 'True';
  } catch {
    return false;
  }
}

/**
 * The media node's key through the product's own `yanki media-node set-key` handler, the secret on
 * standard input; nothing of the key is printed. The product's command wants an elevated local
 * administrator: where this process is one (the CI runner), the rig runs that command itself
 * (`yanki.exe media-node set-key`); in a developer's ordinary shell the test node runs the same
 * handler with only that check substituted (server/tools/Yanki.TestNode, `MediaKeyCommand`). The
 * log says which of the two ran (docs/m5-plan.md, the m5-e2e-rig entry).
 */
async function setNodeKey(
  spec: NodeSpec,
  apiKey: string,
  secret: string,
  log: (line: string) => void,
): Promise<void> {
  // The node's own options: the same database, folders, settings and key ring.
  const nodeOptions = withoutServeAndUrls(nodeArguments(spec));
  const elevated = await isElevatedAdministrator();
  const [program, args, path] = elevated
    ? ([
        serverPrograms().yanki,
        [
          'media-node',
          'set-key',
          MEDIA_NODE_NAME,
          '--key-name',
          apiKey,
          '--secret-file',
          '-',
          ...nodeOptions,
        ],
        "the product's command (yanki.exe media-node set-key; this process is an elevated administrator)",
      ] as const)
    : ([
        serverPrograms().testNode,
        ['--testnode-media-set-key', MEDIA_NODE_NAME, '--key-name', apiKey, ...nodeOptions],
        "the test node's verb (yanki-testnode --testnode-media-set-key; this process is not elevated)",
      ] as const);
  const code = await new Promise<{ code: number; output: string }>((resolve, reject) => {
    const child = spawn(program, args, {
      env: nodeEnvironment(spec.instance, spec.database),
      cwd: spec.runDir,
      windowsHide: true,
      stdio: ['pipe', 'pipe', 'pipe'],
    });
    let output = '';
    child.stdout.on('data', (chunk: Buffer) => (output += chunk.toString()));
    child.stderr.on('data', (chunk: Buffer) => (output += chunk.toString()));
    child.on('error', reject);
    child.on('exit', (exit) => {
      resolve({ code: exit ?? -1, output });
    });
    child.stdin.end(`${secret}\n`);
  });
  // The command never echoes the secret or the key's name (MediaNodeCommand): its output may be shown.
  if (code.code !== 0)
    throw new Error(
      `yanki media-node set-key (${path}) exited with ${String(code.code)}: ${code.output.trim()}`,
    );
  log(`media: the media node's key was set by ${path}`);
}

/** Writes LiveKit's configuration into the run's LiveKit folder, then starts it (`launchLiveKit`). */
async function startLiveKit(
  runDir: string,
  binary: string,
  spec: { port: number; udpPort: number; apiKey: string; secret: string; webhook: string },
): Promise<number> {
  writeFileSync(join(runDir, MEDIA_LIVEKIT_FOLDER, 'livekit.yaml'), liveKitConfig(spec));
  return launchLiveKit(runDir, binary, spec);
}

/**
 * Starts LiveKit from the run's configuration (`livekit.yaml` in its folder, written by `startLiveKit`) with the
 * run's key in its environment, its output appended to the run's log; the run's state names the process at once.
 * Waits for its HTTP answer; refuses (and stops it) when it holds a socket beyond loopback. The one way the rig
 * starts LiveKit: the first start and every restart of a flow (flows/calls-real.ts, `startLiveKitAgain`).
 */
export async function launchLiveKit(
  runDir: string,
  binary: string,
  spec: { port: number; apiKey: string; secret: string },
): Promise<number> {
  const folder = join(runDir, MEDIA_LIVEKIT_FOLDER);
  const env: NodeJS.ProcessEnv = {};
  for (const [key, value] of Object.entries(process.env))
    if (!key.toUpperCase().startsWith('YANKI')) env[key] = value;
  env.LIVEKIT_KEYS = `${spec.apiKey}: ${spec.secret}`;
  const out = openSync(join(folder, 'livekit.log'), 'a');
  // Detached: started from a test worker, it must outlive that worker (on Windows a child that is
  // not detached dies with its starter, libuv's kill-on-close job); stopped by process id. A
  // restart without it died with the worker that ran the restart flow, and every later media flow
  // found the media part stopped (m5-rig-livekit-detach).
  const child = spawn(binary, ['--config', join(folder, 'livekit.yaml')], {
    env,
    cwd: folder,
    windowsHide: true,
    detached: true,
    stdio: ['ignore', out, out],
  });
  closeSync(out);
  if (child.pid === undefined) throw new Error('livekit-server.exe did not start');
  const pid = child.pid;
  updateState(runDir, { liveKitPid: pid });
  child.unref();
  const exited = new Promise<number>((resolve) => {
    child.on('exit', (code) => {
      resolve(code ?? -1);
    });
  });
  const deadline = Date.now() + 30_000;
  for (;;) {
    const code = await Promise.race([exited, sleep(250).then(() => null)]);
    if (code !== null)
      throw new Error(`livekit-server.exe exited with ${String(code)}; see ${folder}`);
    try {
      const response = await fetch(`http://127.0.0.1:${String(spec.port)}/`, {
        signal: AbortSignal.timeout(2_000),
      });
      if (response.ok) break;
    } catch {
      // Not listening yet.
    }
    if (Date.now() > deadline)
      throw new Error(`livekit-server.exe was not ready in 30 s; see ${folder}`);
  }
  const outside = await nonLoopbackSockets(pid);
  if (outside.length > 0) {
    await killNode(pid, 'livekit-server.exe');
    throw new Error(
      `livekit-server.exe opened sockets beyond loopback (${outside.join(', ')}): stopped`,
    );
  }
  return pid;
}

async function start(
  base: { runDir: string; instance: string; webDir: string },
  log: (line: string) => void,
): Promise<MediaRigInfo> {
  const binary = process.env[LIVEKIT_VARIABLE] ?? '';
  if (!existsSync(binary)) throw new Error(`${LIVEKIT_VARIABLE} names no file: ${binary}`);
  await verifyDigest(binary);
  const pinned = pinnedLiveKitVersion();
  const version = await run(binary, ['--version'], { timeoutMs: 30_000 });
  if (!new RegExp(`(^|\\s)v?${pinned.replace(/\./g, '\\.')}\\s*$`).test(version.output.trim()))
    throw new Error(
      `${LIVEKIT_VARIABLE} is not LiveKit ${pinned} (deploy/livekit/Get-LiveKit.ps1): ${version.output.trim()}`,
    );
  // What a failure is diagnosed from when only the log is at hand (the CI jobs, m5-ci-media).
  log(
    `media: ${binary}, SHA-256 ${readFileSync(`${binary}.sha256`, 'utf8').trim()} (checked), version line "${version.output.trim()}"`,
  );

  // Recorded before anything is created: every exit path stops what follows.
  updateState(base.runDir, { media: true });
  const started = performance.now();
  await createSecondDatabase(base.runDir, base.instance, MEDIA_DATABASE);
  await seed(base.runDir, base.instance, RIG_USERS, { database: MEDIA_DATABASE });
  mkdirSync(join(base.runDir, `share${MEDIA_FOLDERS}`), { recursive: true });
  const [nodePort, liveKitPort, udpPort] = await Promise.all([
    freePort(),
    freePort(),
    freeUdpPort(),
  ]);
  const spec = mediaNodeSpec(base, nodePort, liveKitPort);
  mkdirSync(join(base.runDir, MEDIA_LIVEKIT_FOLDER), { recursive: true });
  const apiKey = `APIe2e${randomBytes(6).toString('hex')}`;
  const secret = randomBytes(36).toString('base64url');
  await setNodeKey(spec, apiKey, secret, log);
  writeFileSync(
    join(base.runDir, MEDIA_LIVEKIT_FOLDER, KEYS_FILE),
    JSON.stringify({ url: `http://127.0.0.1:${String(liveKitPort)}`, apiKey, secret }),
  );
  const liveKitPid = await startLiveKit(base.runDir, binary, {
    port: liveKitPort,
    udpPort,
    apiKey,
    secret,
    webhook: `http://127.0.0.1:${String(nodePort)}/internal/livekit/webhook/${MEDIA_NODE_NAME}`,
  });
  log(
    `media: LiveKit (pid ${String(liveKitPid)}) listens on ${(await socketsOf(liveKitPid)).join(', ')}`,
  );
  // Started from a test worker; the run's later workers use it too (`mediaRig`). With a console of its own
  // (rig/console.ts): it outlives the worker as a detached one does, and a flow can also stop it in order
  // (`restartMediaNode`).
  await startNodeWithConsole(spec);
  log(
    `media: LiveKit ${pinned} and the media node in ${((performance.now() - started) / 1000).toFixed(1)} s`,
  );
  return {
    nodeUrl: `http://127.0.0.1:${String(nodePort)}`,
    liveKitUrl: `http://127.0.0.1:${String(liveKitPort)}`,
    liveKitPid,
  };
}

/** What media.json says, checked against the processes it names. */
function known(runDir: string, file: string): MediaRigInfo {
  const info = JSON.parse(readFileSync(file, 'utf8')) as MediaRigInfo;
  if ('error' in info) return info;
  const state = readState(runDir);
  if (isAlive(state?.liveKitPid) && isAlive(state?.mediaNodePid)) return info;
  return { error: 'the media part of this run stopped' };
}

/**
 * The run's media part: started on the first call of the run, then the same for every later call
 * (also from a new test worker after a failed flow: LiveKit and the media node are detached from
 * the worker that started them). A start that failed is not tried again: its
 * reason is every later caller's answer. Callers in other workers at the same moment do not start
 * a second one: the first takes `media.lock` exclusively, the others wait for its `media.json`
 * (a second start would fail and its clean-up would stop the first one's processes).
 */
export async function mediaRig(
  base: { runDir: string; instance: string; webDir: string },
  log: (line: string) => void = () => undefined,
): Promise<MediaRigInfo> {
  const file = join(base.runDir, MEDIA_FILE);
  const lock = join(base.runDir, MEDIA_LOCK);
  const deadline = Date.now() + MEDIA_WAIT_MS;
  for (;;) {
    if (existsSync(file)) return known(base.runDir, file);
    let held: number | undefined;
    try {
      held = openSync(lock, 'wx');
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code !== 'EEXIST') throw error;
    }
    if (held !== undefined) {
      closeSync(held);
      break;
    }
    if (Date.now() > deadline)
      return {
        error: `the media part of this run was not ready in ${String(MEDIA_WAIT_MS / 1000)} s (another worker holds ${MEDIA_LOCK})`,
      };
    await sleep(250);
  }
  try {
    // Written by a caller that held the lock just before this one.
    if (existsSync(file)) return known(base.runDir, file);
    let info: MediaRigInfo;
    try {
      info = await start(base, log);
    } catch (error) {
      await stopMedia(base.runDir);
      info = { error: error instanceof Error ? error.message : String(error) };
    }
    writeFileSync(file, JSON.stringify(info, null, 2));
    return info;
  } finally {
    rmSync(lock, { force: true });
  }
}

/**
 * The rooms LiveKit itself holds now (its room service, `ListRooms`), by name: a call's room is
 * named by the call's id. Asked with a short admin token of the run's key.
 */
export async function liveKitRooms(runDir: string): Promise<string[]> {
  const { url, apiKey, secret } = JSON.parse(
    readFileSync(join(runDir, MEDIA_LIVEKIT_FOLDER, KEYS_FILE), 'utf8'),
  ) as { url: string; apiKey: string; secret: string };
  const now = Math.floor(Date.now() / 1000);
  const part = (value: unknown) => Buffer.from(JSON.stringify(value)).toString('base64url');
  const unsigned = `${part({ alg: 'HS256', typ: 'JWT' })}.${part({
    iss: apiKey,
    sub: 'e2e-rig',
    nbf: now - 5,
    exp: now + 60,
    video: { roomList: true },
  })}`;
  const token = `${unsigned}.${createHmac('sha256', secret).update(unsigned).digest('base64url')}`;
  const response = await fetch(`${url}/twirp/livekit.RoomService/ListRooms`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
    body: '{}',
    signal: AbortSignal.timeout(10_000),
  });
  if (!response.ok) throw new Error(`LiveKit ListRooms: ${String(response.status)}`);
  const body = (await response.json()) as { rooms?: { name?: string }[] };
  return (body.rooms ?? []).map((room) => room.name ?? '');
}

/** How the media node goes in `restartMediaNode`: Ctrl+C (the drain, then the exit) or killed. */
export type NodeStop = 'orderly' | 'kill';

/** The moments of a media node restart (`Date.now()`, ms). */
export interface NodeRestart {
  /** The stop was asked for (Ctrl+C raised, or the kill sent). */
  readonly stopAt: number;
  /** The old process was gone. */
  readonly exitedAt: number;
  /** The new process answered `/readyz` with 200. */
  readonly readyAt: number;
  readonly oldPid: number;
  readonly newPid: number;
}

/** What a client meets on the node's port during a pause (`NodePause`). */
export type NodeAway = 'closed' | '503';

/** A longer absence of the node in `restartMediaNode` (off unless a flow asks for it). */
export interface NodePause {
  /** From the old process's end to the new one's start, ms (the new one's own start comes on top). */
  readonly downMs: number;
  /**
   * `closed` (the default): nothing listens, as between an upgrade's stop and start. `503`: every
   * request is refused with 503 at once, as a node that is up but not ready (or a load balancer)
   * answers.
   */
  readonly answers?: NodeAway;
}

/** Waits out `pause` on the stopped node's port. */
async function away(port: number, { downMs, answers = 'closed' }: NodePause): Promise<void> {
  if (answers === 'closed') {
    await sleep(downMs);
    return;
  }
  const refuse = createServer((_request, response) => {
    response.writeHead(503, { Connection: 'close' }).end();
  });
  refuse.on('upgrade', (_request, socket) => {
    socket.on('error', () => undefined);
    socket.end(
      'HTTP/1.1 503 Service Unavailable\r\nConnection: close\r\nContent-Length: 0\r\n\r\n',
    );
  });
  await new Promise<void>((resolve, reject) => {
    refuse.once('error', reject);
    refuse.listen(port, '127.0.0.1', resolve);
  });
  try {
    await sleep(downMs);
  } finally {
    await new Promise<void>((resolve) => {
      refuse.close(() => {
        resolve();
      });
      refuse.closeAllConnections();
    });
  }
}

/** How long an orderly stop may take before the restart fails (the rig's drain is 0 s). */
const ORDERLY_STOP_MS = 60_000;

/**
 * Stops the run's media node and starts it again as the rig started it (`mediaNodeSpec`): the same program,
 * database, data, search and log folders, key ring, settings and ports; LiveKit is not touched. `orderly`
 * raises Ctrl+C on the node's own console (the host's stop: the drain, then the exit; rig/console.ts),
 * `kill` ends the process at once (`taskkill /F`, as a crash or a killed service). Only the process id the
 * run's state holds is stopped. The run's state names the new process, so every clean-up path stops it.
 * With `pause` the node stays away longer before it starts (flows/calls-node-away.long.ts).
 */
export async function restartMediaNode(
  base: { runDir: string; instance: string; webDir: string },
  how: NodeStop,
  pause?: NodePause,
): Promise<NodeRestart> {
  const info = JSON.parse(readFileSync(join(base.runDir, MEDIA_FILE), 'utf8')) as MediaRigInfo;
  if ('error' in info) throw new Error(`the run has no media part: ${info.error}`);
  const oldPid = readState(base.runDir)?.mediaNodePid;
  if (oldPid === undefined || !isAlive(oldPid)) throw new Error('the media node does not run');
  const spec = mediaNodeSpec(
    base,
    Number(new URL(info.nodeUrl).port),
    Number(new URL(info.liveKitUrl).port),
  );
  const stopAt = Date.now();
  if (how === 'orderly') {
    await interrupt(oldPid);
    if (!(await waitForExit(oldPid, ORDERLY_STOP_MS))) {
      await killNode(oldPid);
      throw new Error(
        `the media node did not stop in ${String(ORDERLY_STOP_MS / 1000)} s after Ctrl+C: killed`,
      );
    }
  } else {
    await killNode(oldPid);
    if (!(await waitForExit(oldPid, 10_000))) throw new Error('the media node was not killed');
  }
  const exitedAt = Date.now();
  if (pause !== undefined) await away(spec.port, pause);
  const newPid = await startNodeWithConsole(spec);
  return { stopAt, exitedAt, readyAt: Date.now(), oldPid, newPid };
}
