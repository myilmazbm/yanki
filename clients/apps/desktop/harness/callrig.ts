// The node with real media for the call scenarios (call.ts), from the web end-to-end rig as it offers it to plain Node
// (clients/apps/web/e2e/rig/media.ts, m5-e2e-rig): the official LiveKit server of the pinned version as a plain child
// process with every listener on 127.0.0.1, its binary named by YANKIE2E_LIVEKIT and checked against the digest beside
// it before every start; the run's key and secret made for the run and kept in the run's folder only; a node configured
// as an installation is against it (the media node by name, its key through the product's handler, LiveKit's webhook
// to the node, the call jobs). The node's PublicUrl is its own loopback origin: the shell is pointed at it directly
// (the signalling address the node hands out is on that origin, so a front of another origin would not do).
//
// Everything is recorded in the run's state before it is created and removed by `stop()`; a run killed half way is
// cleaned up by the harness's watchdog (watchdog.ts) or the next run's sweep.
import { randomBytes } from 'node:crypto';
import { cpSync, existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import {
  liveKitRooms,
  mediaRig,
  mediaSkipReason,
  nonLoopbackSockets,
} from '../../web/e2e/rig/media.ts';
import { workRoot } from '../../web/e2e/rig/paths.ts';
import * as rigInfo from '../../web/e2e/rig/rig-info.ts';
import * as runState from '../../web/e2e/rig/run-state.ts';
import * as server from '../../web/e2e/rig/server.ts';
import * as webBuild from '../../web/e2e/rig/web-build.ts';

/** The media node's database on the run's instance (rig/media.ts names it so). */
const MEDIA_DATABASE = `${server.DATABASE}_media`;
/** The seeded session's lifetime on the media node (rig/server.ts `seed`, its default). */
export const CALL_SESSION_HOURS = 12;

export interface CallRig {
  readonly runDir: string;
  /** The node with real media: its own loopback origin, its PublicUrl. */
  readonly nodeUrl: string;
  readonly liveKitPid: number;
  token(ordinal: number): string;
  /** The HTTP API as seeded user `ordinal` (a bearer token), straight at the node. */
  api(ordinal: number, path: string, method?: string): Promise<{ status: number; body: unknown }>;
  /** The rooms LiveKit holds now, by name (a call's room is named by its id). */
  rooms(): Promise<string[]>;
  /** Sockets of LiveKit beyond loopback (the only good answer is none). */
  outside(): Promise<string[]>;
  /** `yanki <args>` against the media node's database (the update commands), with `--set` values added. */
  cli(args: readonly string[], settings?: readonly string[]): Promise<runState.CommandResult>;
  stop(): Promise<string[]>;
}

/** Why the call scenarios cannot run here (YANKIE2E_LIVEKIT unset), or null. */
export function callSkipReason(): string | null {
  return mediaSkipReason();
}

export async function startCallRig(log: (line: string) => void): Promise<CallRig> {
  await runState.sweep();
  const { runId, runDir } = runState.createRun();
  const stop = async () => {
    const left = await runState.cleanUp(runDir);
    if (left.length > 0) log(`[call-rig] could not remove ${left.join(', ')}`);
    return left;
  };
  try {
    process.env.YANKILOAD_RUN_SECRET ??= randomBytes(36).toString('base64');
    const builtWeb = join(workRoot(), 'build', 'web');
    // The kept build is reused only when it was made from this checkout's source as it is now; the
    // log says which source the shell is served (web/e2e/rig/web-build.ts).
    await webBuild.keptWebBuild(builtWeb, true, (line) => {
      log(`[call-rig] ${line}`);
    });
    const webDir = join(runDir, 'web');
    cpSync(builtWeb, webDir, { recursive: true });
    for (const program of [server.serverPrograms().yanki, server.serverPrograms().testNode])
      if (!existsSync(program)) throw new Error(`build the node first (dotnet build): ${program}`);
    // The run's instance (its first database stays empty: only the media node's is used).
    const instance = await server.createDatabase(runDir, runId);
    mkdirSync(join(runDir, 'logs'), { recursive: true });
    // Windows sign-in (Negotiate) off on the media node, through its data folder's own configuration file (the
    // node's `--data-dir` loads `appsettings.Local.json` from it; docs/configuration.md): the shell's first page is
    // the sign-in page, whose silent Windows sign-in would put a Negotiate challenge to the shell's WebView2, answered
    // with this machine's user or with Windows' credential dialog on the owner's screen. rig/media.ts (the web flows'
    // ground) leaves it on; its browsers carry their cookie before their first page and never see that page.
    const mediaData = join(runDir, runState.MEDIA_NODE_FOLDER);
    mkdirSync(mediaData, { recursive: true });
    writeFileSync(
      join(mediaData, 'appsettings.Local.json'),
      JSON.stringify({ Yanki: { Identity: { Negotiate: { Enabled: false } } } }),
    );
    const info = await mediaRig({ runDir, instance, webDir }, (line) => {
      log(`[call-rig] ${line}`);
    });
    if ('error' in info) throw new Error(`the media part could not start: ${info.error}`);
    // Before any shell starts: the node must not challenge for Windows sign-in.
    const negotiate = await fetch(`${info.nodeUrl}/api/v1/auth/negotiate`, { method: 'POST' });
    const challenge = negotiate.headers.get('www-authenticate');
    if (challenge !== null)
      throw new Error(
        `the media node still challenges for Windows sign-in (${String(negotiate.status)}, ${challenge.split(' ')[0] ?? ''}): stopped before any shell starts`,
      );
    const token = (ordinal: number) => rigInfo.sessionToken(ordinal);
    const api = async (ordinal: number, path: string, method = 'GET') => {
      const r = await fetch(`${info.nodeUrl}${path}`, {
        method,
        headers: { Authorization: `Bearer ${token(ordinal)}` },
      });
      const text = await r.text();
      return {
        status: r.status,
        body: text.startsWith('{') ? (JSON.parse(text) as unknown) : text,
      };
    };
    const cli = (args: readonly string[], settings: readonly string[] = []) => {
      const full = [...args, '--data-dir', join(runDir, 'cli-media')];
      for (const s of settings) full.push('--set', s);
      return runState.run(server.serverPrograms().yanki, full, {
        env: server.nodeEnvironment(instance, MEDIA_DATABASE),
        cwd: runDir,
        timeoutMs: 120_000,
      });
    };
    log(`[call-rig] media node at ${info.nodeUrl} (LiveKit pid ${String(info.liveKitPid)})`);
    return {
      runDir,
      nodeUrl: info.nodeUrl,
      liveKitPid: info.liveKitPid,
      token,
      api,
      rooms: () => liveKitRooms(runDir),
      outside: () => nonLoopbackSockets(info.liveKitPid),
      cli,
      stop,
    };
  } catch (error) {
    await stop();
    throw error;
  }
}
