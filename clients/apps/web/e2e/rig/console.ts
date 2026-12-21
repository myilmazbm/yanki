// A node process with a console of its own (m5-e2e-api-restart), so the rig can stop it the way an operator
// stops a node: Ctrl+C, which the host takes as an orderly stop (the drain runs, then the node exits). A
// process Node starts `detached` has no console at all (libuv's DETACHED_PROCESS) and can only be killed; one
// it starts without `detached` is in libuv's kill-on-close job and dies with the test worker that started it.
// So the rig starts the node through a short-lived Windows PowerShell that creates it with a hidden console
// (`CreateNoWindow`, no window ever shows) and exits: the node is outside the worker's job (libuv's job lets
// grandchildren break away) and outlives the worker as a detached one does. The interrupt attaches a second
// short-lived Windows PowerShell to that console and raises Ctrl+C there; only the node and the helper share
// that console, and the helper ignores the event itself. Server/tools/Yanki.Cluster does the same for its
// nodes (`Native.Interrupt`). Plain Node (type stripping), no Playwright.
import { spawn } from 'node:child_process';
import { readFileSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { isAlive, run } from './run-state.ts';

/** Windows' quoting of one argument for a command line (CommandLineToArgvW's rules, as libuv quotes). */
export function quoteArgument(argument: string): string {
  if (argument !== '' && !/[\s"]/.test(argument)) return argument;
  let quoted = '"';
  let backslashes = 0;
  for (const character of argument) {
    if (character === '\\') {
      backslashes += 1;
      continue;
    }
    if (character === '"') {
      quoted += '\\'.repeat(backslashes * 2 + 1) + '"';
    } else {
      quoted += '\\'.repeat(backslashes) + character;
    }
    backslashes = 0;
  }
  return `${quoted}${'\\'.repeat(backslashes * 2)}"`;
}

/** A Windows PowerShell script as `-EncodedCommand` takes it (UTF-16LE, base64): no quoting of its text. */
function encoded(script: string): string {
  return Buffer.from(script, 'utf16le').toString('base64');
}

/**
 * Starts the program with a hidden console of its own, Ctrl+C handling switched on (a shell can start with it
 * ignored and the state is inherited: Yanki.Cluster's `Native.AllowCtrlC`), the given environment and folder,
 * its standard handles on that console. The launch's own variables are taken out of the program's
 * environment. Returns the program's process id once it runs.
 */
const LAUNCH = `
$ErrorActionPreference = 'Stop'
trap { [System.IO.File]::WriteAllText($env:YANKIE2E_LAUNCH_PID_FILE + '.error', [string]$_); exit 2 }
Add-Type -Namespace YankiE2e -Name Launch -MemberDefinition '[DllImport("kernel32.dll")] public static extern bool SetConsoleCtrlHandler(System.IntPtr handler, bool add);'
[void][YankiE2e.Launch]::SetConsoleCtrlHandler([System.IntPtr]::Zero, $false)
$start = New-Object System.Diagnostics.ProcessStartInfo
$start.FileName = $env:YANKIE2E_LAUNCH_PROGRAM
$start.Arguments = $env:YANKIE2E_LAUNCH_ARGUMENTS
$start.WorkingDirectory = $env:YANKIE2E_LAUNCH_FOLDER
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$pidFile = $env:YANKIE2E_LAUNCH_PID_FILE
foreach ($name in @('YANKIE2E_LAUNCH_PROGRAM', 'YANKIE2E_LAUNCH_ARGUMENTS', 'YANKIE2E_LAUNCH_FOLDER', 'YANKIE2E_LAUNCH_PID_FILE')) {
  $start.EnvironmentVariables.Remove($name)
}
$process = [System.Diagnostics.Process]::Start($start)
[System.IO.File]::WriteAllText($pidFile, [string]$process.Id)
`;

/**
 * Raises Ctrl+C on the console of the process whose id is in YANKIE2E_INTERRUPT_PID: leave the helper's own
 * console, attach to that one, ignore the event here, raise it for the console's processes (the node), leave.
 * Exit 0 when raised, 3 when the console could not be attached, 4 when the event could not be raised.
 */
const INTERRUPT = `
$ErrorActionPreference = 'Stop'
Add-Type -Namespace YankiE2e -Name Interrupt -MemberDefinition @'
[DllImport("kernel32.dll")] static extern bool FreeConsole();
[DllImport("kernel32.dll")] static extern bool AttachConsole(uint processId);
[DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(System.IntPtr handler, bool add);
[DllImport("kernel32.dll")] static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);
public static int Run(uint processId) {
  FreeConsole();
  if (!AttachConsole(processId)) return 3;
  SetConsoleCtrlHandler(System.IntPtr.Zero, true);
  bool sent = GenerateConsoleCtrlEvent(0, 0);
  System.Threading.Thread.Sleep(500);
  FreeConsole();
  return sent ? 0 : 4;
}
'@
exit [YankiE2e.Interrupt]::Run([uint32]$env:YANKIE2E_INTERRUPT_PID)
`;

const POWERSHELL = 'powershell.exe';
const POWERSHELL_OPTIONS = ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass'] as const;

/**
 * Starts `program` with `args` and a hidden console of its own (see the file's comment); returns its process
 * id. `pidFile` (in the run folder) carries the id from the launcher and is removed afterwards.
 */
export async function startWithConsole(spec: {
  program: string;
  args: readonly string[];
  env: NodeJS.ProcessEnv;
  cwd: string;
  pidFile: string;
}): Promise<number> {
  const errorFile = `${spec.pidFile}.error`;
  rmSync(spec.pidFile, { force: true });
  rmSync(errorFile, { force: true });
  // No pipes: the node inherits the launcher's inheritable handles (.NET starts it with handle inheritance),
  // and a pipe of this process held by the node would outlive the launch. Errors come back in a file.
  const code = await new Promise<number>((resolve, reject) => {
    const child = spawn(POWERSHELL, [...POWERSHELL_OPTIONS, '-EncodedCommand', encoded(LAUNCH)], {
      env: {
        ...spec.env,
        YANKIE2E_LAUNCH_PROGRAM: spec.program,
        YANKIE2E_LAUNCH_ARGUMENTS: spec.args.map(quoteArgument).join(' '),
        YANKIE2E_LAUNCH_FOLDER: spec.cwd,
        YANKIE2E_LAUNCH_PID_FILE: spec.pidFile,
      },
      windowsHide: true,
      stdio: 'ignore',
    });
    const timer = setTimeout(() => {
      child.kill();
    }, 120_000);
    child.on('error', (error) => {
      clearTimeout(timer);
      reject(error);
    });
    child.on('exit', (exit) => {
      clearTimeout(timer);
      resolve(exit ?? -1);
    });
  });
  const read = (file: string) => {
    try {
      return readFileSync(file, 'utf8').trim();
    } catch {
      return '';
    }
  };
  const pid = Number(read(spec.pidFile));
  const failure = read(errorFile);
  rmSync(spec.pidFile, { force: true });
  rmSync(errorFile, { force: true });
  if (code !== 0 || !Number.isInteger(pid) || pid <= 0)
    throw new Error(
      `the launcher of ${spec.program} exited with ${String(code)}: ${failure || '(no output)'}`,
    );
  return pid;
}

/** Raises Ctrl+C on the console of `pid` (started by `startWithConsole`); throws when it could not. */
export async function interrupt(pid: number): Promise<void> {
  const result = await run(
    POWERSHELL,
    [...POWERSHELL_OPTIONS, '-EncodedCommand', encoded(INTERRUPT)],
    { env: { ...process.env, YANKIE2E_INTERRUPT_PID: String(pid) }, timeoutMs: 60_000 },
  );
  if (result.code !== 0)
    throw new Error(
      `Ctrl+C could not be raised on process ${String(pid)} (exit ${String(result.code)}): ${result.output.trim() || '(no output)'}`,
    );
}

/** Waits until `pid` is gone; false when it is still running after `timeoutMs`. */
export async function waitForExit(pid: number, timeoutMs: number): Promise<boolean> {
  const deadline = Date.now() + timeoutMs;
  while (isAlive(pid)) {
    if (Date.now() > deadline) return false;
    await sleep(50);
  }
  return true;
}

/** The launcher's process-id file for a node of the run (`pidKey` names it). */
export function pidFileOf(runDir: string, key: string): string {
  return join(runDir, `${key}.launch`);
}
