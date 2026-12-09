// Which node program a harness run started and how that node runs (m4-desktop-budgets-history): the program's name, the
// collection mode its runtime configuration asks for, the overrides the node's environment carries, and the mode the
// running process shows. The node writes its mode nowhere a running node can be read from without a new endpoint (its
// instrument dump, docs/load-tools.md, is written only at a requested stop, and the rig ends the node with a kill), so the
// running process is read from outside: the .NET runtime names its server collector's threads ".NET Server GC" (one per
// heap) and its background collector's ".NET BGC" (Windows thread descriptions, GetThreadDescription); a workstation
// collector has no ".NET Server GC" thread. Read-only; read once the node answers /readyz, before the run folder (and
// with it the node's log) is removed.
import { spawn } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';

export interface NodeRuntime {
  /** The program's file name (`yanki.exe`, or the web flows' test node `yanki-testnode.exe`). */
  readonly program: string;
  /** What the program's `<name>.runtimeconfig.json` asks for (`System.GC.Server`, `System.GC.DynamicAdaptationMode`). */
  readonly configured: { readonly serverGc: unknown; readonly dynamicAdaptationMode: unknown };
  /** Names (not values) of the variables in the node's environment that override the collector's configuration. */
  readonly overrideVariables: readonly string[];
  /** The running process, from its threads' descriptions; `null` with `error` when they could not be read. */
  readonly running: {
    readonly mode: 'server' | 'workstation';
    readonly heaps: number;
    readonly backgroundThreads: number;
    readonly threads: number;
    /** Threads whose description the runtime set (".NET ..."): more than none shows the descriptions were readable. */
    readonly runtimeNamedThreads: number;
    readonly source: string;
  } | null;
  readonly error?: string;
}

const OVERRIDE = /^(DOTNET_|COMPLUS_)(GC|SERVERGC|CONCURRENT)/i;

/** The thread descriptions of process `pid` (PowerShell 5.1 with a small P/Invoke; its temporary files under `temp`). */
const SCRIPT = (pid: number) =>
  [
    "$ErrorActionPreference = 'Stop'",
    'Add-Type -TypeDefinition @"',
    'using System; using System.Runtime.InteropServices;',
    'public static class YankiThreadNames {',
    '  [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenThread(int access, bool inherit, int id);',
    '  [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);',
    '  [DllImport("kernel32.dll")] static extern int GetThreadDescription(IntPtr handle, out IntPtr text);',
    '  [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);',
    '  public static string Of(int id) {',
    '    IntPtr h = OpenThread(0x0800, false, id);',
    '    if (h == IntPtr.Zero) return null;',
    '    try { IntPtr t; if (GetThreadDescription(h, out t) < 0) return null; try { return Marshal.PtrToStringUni(t); } finally { LocalFree(t); } }',
    '    finally { CloseHandle(h); }',
    '  }',
    '}',
    '"@',
    `$names = @((Get-Process -Id ${String(pid)}).Threads | ForEach-Object { [YankiThreadNames]::Of($_.Id) })`,
    "@{ threads = $names.Count; server = @($names | Where-Object { $_ -eq '.NET Server GC' }).Count; bgc = @($names | Where-Object { $_ -eq '.NET BGC' }).Count; runtime = @($names | Where-Object { $_ -like '.NET *' }).Count } | ConvertTo-Json -Compress",
  ].join('\n');

function threadNames(
  pid: number,
  temp: string,
): Promise<{ threads: number; server: number; bgc: number; runtime: number }> {
  mkdirSync(temp, { recursive: true });
  return new Promise((ok, fail) => {
    const encoded = Buffer.from(SCRIPT(pid), 'utf16le').toString('base64');
    const ps = spawn(
      'powershell.exe',
      ['-NoProfile', '-NonInteractive', '-EncodedCommand', encoded],
      {
        windowsHide: true,
        stdio: ['ignore', 'pipe', 'pipe'],
        // Add-Type compiles into the temporary folder: this run's, not the user's.
        env: { ...process.env, TEMP: temp, TMP: temp },
      },
    );
    let out = '';
    let err = '';
    ps.stdout.on('data', (d: Buffer) => (out += d.toString()));
    ps.stderr.on('data', (d: Buffer) => (err += d.toString()));
    ps.on('error', fail);
    ps.on('close', (code) => {
      const line = out
        .split(/\r?\n/)
        .map((l) => l.trim())
        .find((l) => l.startsWith('{'));
      if (code !== 0 || line === undefined) {
        fail(new Error(`exit ${String(code)}: ${err.trim().slice(0, 300)}`));
        return;
      }
      ok(JSON.parse(line) as { threads: number; server: number; bgc: number; runtime: number });
    });
  });
}

/** The node `program` started as `pid` with `env`; `temp` is a folder of the run for PowerShell's compiler. */
export async function readNodeRuntime(
  program: string,
  pid: number,
  env: NodeJS.ProcessEnv,
  temp: string,
): Promise<NodeRuntime> {
  const configFile = join(dirname(program), `${basename(program, '.exe')}.runtimeconfig.json`);
  const config = existsSync(configFile)
    ? ((
        JSON.parse(readFileSync(configFile, 'utf8')) as {
          runtimeOptions?: { configProperties?: Record<string, unknown> };
        }
      ).runtimeOptions?.configProperties ?? {})
    : {};
  const base = {
    program: basename(program),
    configured: {
      serverGc: config['System.GC.Server'] ?? null,
      dynamicAdaptationMode: config['System.GC.DynamicAdaptationMode'] ?? null,
    },
    overrideVariables: Object.keys(env).filter((k) => OVERRIDE.test(k)),
  };
  try {
    const names = await threadNames(pid, temp);
    // No thread named by the runtime at all: the descriptions were not readable, and "no server thread" means nothing.
    if (names.runtime === 0)
      throw new Error(`none of ${String(names.threads)} threads carries a runtime name`);
    return {
      ...base,
      running: {
        mode: names.server > 0 ? 'server' : 'workstation',
        heaps: names.server > 0 ? names.server : 1,
        backgroundThreads: names.bgc,
        threads: names.threads,
        runtimeNamedThreads: names.runtime,
        source:
          'the running process\'s thread descriptions: ".NET Server GC" threads (one per heap; none under the workstation collector) and ".NET BGC" threads',
      },
    };
  } catch (error) {
    return {
      ...base,
      running: null,
      error: `thread descriptions not read: ${error instanceof Error ? error.message : String(error)}`,
    };
  }
}
