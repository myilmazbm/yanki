// What the rig does to processes and to its LocalDB instance: start a process outside the caller's
// process tree and job (so closing the Claude application or the shell does not end the pilot),
// confine a process to some processors (inherited by what it starts), bind the instance's
// schedulers inside SQL Server, and find what a crashed run left behind. Nothing here changes a
// setting of the machine: WMI's Win32_Process.Create and the desktop shell's ShellExecute start a
// process as the same user, the affinity is the process's own, the scheduler binding is the pilot
// instance's own.
import { randomBytes } from 'node:crypto';
import { existsSync } from 'node:fs';
import { setTimeout as sleep } from 'node:timers/promises';
import { run, isAlive } from '../../../apps/web/e2e/rig/run-state.ts';
import { sql } from '../../../apps/web/e2e/rig/server.ts';

const POWERSHELL = 'powershell.exe';

async function powershell(script: string, env: Record<string, string> = {}): Promise<string> {
  const result = await run(
    POWERSHELL,
    ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command', script],
    { env: { ...process.env, ...env }, timeoutMs: 120_000 },
  );
  if (result.code !== 0)
    throw new Error(`powershell failed: ${result.output.trim().slice(0, 600)}`);
  return result.output.trim();
}

/** Whether this process (and what it starts) runs with an elevated (administrator) token. */
export async function isElevated(): Promise<boolean> {
  const answer = await powershell(
    '([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)',
  );
  return answer.trim().toLowerCase() === 'true';
}

/** The processor affinity mask of a process, in hex. */
export async function affinityOf(pid: number): Promise<string> {
  const answer = await powershell(
    "'{0:X}' -f [int64](Get-Process -Id ([int]$env:PILOT_PID)).ProcessorAffinity",
    { PILOT_PID: String(pid) },
  );
  return answer.trim();
}

export interface Launched {
  readonly pid: number;
  /** wmi: the caller's token; desktop-shell: the desktop's ordinary token (caller elevated). */
  readonly how: 'wmi' | 'desktop-shell';
}

const quote = (text: string) => `"${text}"`;

/**
 * Starts a process that belongs to no shell and no application: its parent is the WMI provider
 * host or the desktop shell, it is in no job of the caller, and it outlives the caller, its shell
 * and the application that started that shell. It gets the full processor mask (the supervisor
 * confines itself when asked).
 *
 * An elevated caller (an administrator's session) would hand WMI its elevated token, and the
 * pilot must not run elevated: then the process is started by the desktop shell (explorer, through
 * its automation object's ShellExecute), which starts it with the user's ordinary token. With
 * `allowElevated` an elevated caller starts it through WMI as it is.
 */
export async function startDetached(
  file: string,
  args: readonly string[],
  directory: string,
  allowElevated: boolean,
): Promise<Launched> {
  const elevated = await isElevated();
  if (!elevated || allowElevated) {
    const output = await powershell(
      '$startup = New-CimInstance -ClassName Win32_ProcessStartup -ClientOnly -Property @{ ShowWindow = [uint16]0 }; ' +
        '$r = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $env:PILOT_COMMAND; CurrentDirectory = $env:PILOT_DIR; ProcessStartupInformation = $startup }; ' +
        "if ($r.ReturnValue -ne 0) { throw ('Win32_Process.Create returned ' + $r.ReturnValue) }; $r.ProcessId",
      { PILOT_COMMAND: [file, ...args].map(quote).join(' '), PILOT_DIR: directory },
    );
    const pid = Number(output.split(/\s+/).at(-1));
    if (!Number.isInteger(pid) || pid <= 0) throw new Error(`no process id from WMI: ${output}`);
    return { pid, how: 'wmi' };
  }
  // The desktop shell gives no process id: a marker on the command line finds the process.
  const marker = `pilot-${randomBytes(8).toString('hex')}`;
  try {
    await powershell(
      '$shell = New-Object -ComObject Shell.Application; $window = 0; ' +
        '$desktop = $shell.Windows().FindWindowSW(0, $null, 8, [ref]$window, 1); ' +
        "$desktop.Document.Application.ShellExecute($env:PILOT_FILE, $env:PILOT_ARGS, $env:PILOT_DIR, 'open', 0)",
      {
        PILOT_FILE: file,
        PILOT_ARGS: [...args, '--launch-id', marker].map(quote).join(' '),
        PILOT_DIR: directory,
      },
    );
  } catch (error) {
    throw new Error(
      `this session is elevated and the desktop shell could not start the pilot with an ordinary token (${String(error).slice(0, 300)}); run the command from an ordinary (not administrator) terminal, or add --allow-elevated`,
      { cause: error },
    );
  }
  for (let attempt = 0; attempt < 60; attempt += 1) {
    await sleep(500);
    const found = await powershell(
      'Get-CimInstance Win32_Process -Filter "Name=\'node.exe\'" | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($env:PILOT_MARKER) } | ForEach-Object { $_.ProcessId }',
      { PILOT_MARKER: marker },
    );
    const pid = Number(found.split(/\s+/)[0]);
    if (Number.isInteger(pid) && pid > 0) return { pid, how: 'desktop-shell' };
  }
  throw new Error('the desktop shell did not start the process in 30 s');
}

/** "24-31" → the affinity mask of processors 24 to 31. */
export function maskOf(range: string): bigint {
  const match = /^(\d+)-(\d+)$/.exec(range.trim());
  if (match?.[1] === undefined || match[2] === undefined)
    throw new Error(`--confine takes a range of logical processors such as 24-31, not "${range}"`);
  const low = Number(match[1]);
  const high = Number(match[2]);
  if (low > high || high > 63) throw new Error(`--confine ${range}: not a processor range`);
  let mask = 0n;
  for (let cpu = low; cpu <= high; cpu += 1) mask |= 1n << BigInt(cpu);
  return mask;
}

/** Sets the affinity of `pid` (processes it starts afterwards inherit it). */
export async function confineProcess(pid: number, range: string): Promise<void> {
  await powershell(
    '(Get-Process -Id ([int]$env:PILOT_PID)).ProcessorAffinity = [IntPtr][int64]$env:PILOT_MASK',
    { PILOT_PID: String(pid), PILOT_MASK: String(maskOf(range)) },
  );
}

/** The processes (pid) whose command line names `folder`: browsers a crashed run left open. */
export async function processesUnder(folder: string, images: readonly string[]): Promise<number[]> {
  const filter = images.map((image) => `Name='${image}'`).join(' OR ');
  const output = await powershell(
    `Get-CimInstance Win32_Process -Filter "${filter}" | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($env:PILOT_FOLDER) } | ForEach-Object { $_.ProcessId }`,
    { PILOT_FOLDER: folder },
  );
  return output
    .split(/\s+/)
    .map(Number)
    .filter((pid) => Number.isInteger(pid) && pid > 0);
}

export async function killTree(pid: number): Promise<void> {
  if (!isAlive(pid)) return;
  await run('taskkill', ['/PID', String(pid), '/T', '/F'], { timeoutMs: 60_000 });
}

/** The image name of a running process, or null (a pid reused by another program is told apart). */
export async function imageOf(pid: number): Promise<string | null> {
  if (!isAlive(pid)) return null;
  const { output } = await run('tasklist', ['/FI', `PID eq ${String(pid)}`, '/FO', 'CSV', '/NH']);
  const match = /^"([^"]+)"/.exec(output.trim());
  return match?.[1] ?? null;
}

export async function instanceExists(instance: string): Promise<boolean> {
  const { output } = await run('sqllocaldb', ['info']);
  return output
    .split(/\r?\n/)
    .map((line) => line.trim())
    .includes(instance);
}

export async function startInstance(instance: string): Promise<void> {
  const result = await run('sqllocaldb', ['start', instance], { timeoutMs: 120_000 });
  if (result.code !== 0) throw new Error(`sqllocaldb start failed: ${result.output.trim()}`);
}

export async function stopInstance(instance: string): Promise<void> {
  if (await instanceExists(instance))
    await run('sqllocaldb', ['stop', instance], { timeoutMs: 120_000 });
}

/**
 * Binds the instance's schedulers to `range` inside SQL Server, or back to automatic when `range`
 * is undefined (an affinity set on sqlservr.exe from outside is undone by SQL Server within a
 * minute). Restarts the instance only when the binding changes. Returns what it found and did.
 */
export async function bindInstance(instance: string, range: string | undefined): Promise<string> {
  const read = async () =>
    (
      await sql(
        instance,
        'master',
        "SET NOCOUNT ON; SELECT CONCAT((SELECT affinity_type_desc FROM sys.dm_os_sys_info), ' ', " +
          "(SELECT COUNT(*) FROM sys.dm_os_schedulers WHERE status = 'VISIBLE ONLINE'), ' ', " +
          "(SELECT MIN(cpu_id) FROM sys.dm_os_schedulers WHERE status = 'VISIBLE ONLINE'), '-', " +
          "(SELECT MAX(cpu_id) FROM sys.dm_os_schedulers WHERE status = 'VISIBLE ONLINE'));",
      )
    ).trim();
  const before = await read();
  const wanted = range === undefined ? 'AUTO' : range.replace('-', ' TO ');
  const manual = before.startsWith('MANUAL');
  const matches =
    range === undefined ? !manual : manual && before.endsWith(` ${range.replace(' ', '')}`);
  if (matches) return `schedulers ${before} (unchanged)`;
  await sql(instance, 'master', `ALTER SERVER CONFIGURATION SET PROCESS AFFINITY CPU = ${wanted};`);
  await run('sqllocaldb', ['stop', instance], { timeoutMs: 120_000 });
  await startInstance(instance);
  return `schedulers ${before} -> ${await read()}`;
}

export function exists(path: string): boolean {
  return existsSync(path);
}
