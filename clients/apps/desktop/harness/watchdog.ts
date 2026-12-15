// node harness/watchdog.ts <ownerPid> <DESKTOP_OUT>
// Started detached by main.ts. When the harness dies without its own clean-up (killed, crashed), this removes what the
// run left: every test-build shell whose command line carries the run's output folder is asked to quit (a shell that
// is killed leaves its tray icon behind), and killed only if it does not end; the browsers of the run (Edge and
// WebView2 processes whose command line carries the folder: their profiles live there); then every run of the web rig
// in this run's work folder whose owner is gone (its nodes, LiveKit, the LocalDB instance, the folder: run-state.ts).
// When the harness ends first, this just exits.
import { spawn } from 'node:child_process';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { isAlive, run, sweep } from '../../web/e2e/rig/run-state.ts';
import { outMarker, outTooGeneral } from './outfolder.ts';

const [ownerText, out] = process.argv.slice(2);
const owner = Number(ownerText);
if (out === undefined || out === '' || !Number.isInteger(owner)) process.exit(2);
// The run's folder followed by a separator (a profile or data folder inside it), never a bare prefix; and no process
// is stopped for a folder too general to be the run's own (main.ts refuses to start with one as well).
const marker = outMarker(out);
const mayStop = outTooGeneral(out) === null;

/**
 * Pids of `images` whose command line carries the run's output folder and a separator (the marker handed over in the
 * environment); none when the folder is too general.
 */
async function ours(images: readonly string[]): Promise<number[]> {
  if (!mayStop) return [];
  const filter = images.map((i) => `Name='${i}'`).join(' OR ');
  const { output } = await run(
    'powershell.exe',
    [
      '-NoProfile',
      '-NonInteractive',
      '-Command',
      `Get-CimInstance Win32_Process -Filter "${filter}" | Where-Object { $_.CommandLine -and $_.CommandLine.ToLowerInvariant().Contains($env:YANKI_WATCH_OUT) } | ForEach-Object { $_.ProcessId }`,
    ],
    { env: { ...process.env, YANKI_WATCH_OUT: marker }, timeoutMs: 60_000 },
  );
  return output
    .split(/\r?\n/)
    .map((l) => Number(l.trim()))
    .filter((pid) => Number.isInteger(pid) && pid > 0 && pid !== process.pid);
}

async function cleanUp(): Promise<void> {
  const shells = await ours(['yanki-desktop.exe']);
  if (shells.length > 0) {
    const exe = process.env.DESKTOP_SHELL_EXE_RESOLVED ?? '';
    if (exe !== '') {
      // The single-instance channel is the application's: a second start with --quit reaches the running shell.
      const quit = spawn(exe, ['--test-data-dir', join(out ?? '', 'watchdog'), '--quit'], {
        stdio: 'ignore',
        windowsHide: true,
      });
      await Promise.race([new Promise((ok) => quit.on('exit', ok)), sleep(15_000)]);
    }
    for (let i = 0; i < 100 && shells.some(isAlive); i += 1) await sleep(200);
    for (const pid of shells.filter(isAlive))
      await run('taskkill', ['/PID', String(pid), '/T', '/F']);
  }
  for (const pid of await ours(['msedge.exe', 'msedgewebview2.exe']))
    if (isAlive(pid)) await run('taskkill', ['/PID', String(pid), '/T', '/F']);
  // Every run of the work folder whose owner is gone (this harness's), as the next run's start would.
  await sweep();
}

for (;;) {
  if (!isAlive(owner)) {
    // Give a clean-up that is still finishing a moment.
    await sleep(2_000);
    await cleanUp();
    process.exit(0);
  }
  await sleep(1_000);
}
