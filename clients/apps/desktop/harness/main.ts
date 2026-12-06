// Runs scenarios against the shell's test build (src-tauri/target/test-run/release) and one real node for the whole run:
//   DESKTOP_OUT=<scratch folder> node harness/main.ts <scenario> [...]
// on processors 0-23 (cmd /c start /b /wait /affinity FFFFFF ...). Each scenario writes
// <DESKTOP_OUT>/results/<scenario>.json; every shell is asked to quit, the node is stopped and its LocalDB instance
// and folders are removed. The web end-to-end rig's work folder (YANKIE2E_WORK) defaults to <DESKTOP_OUT>/e2e-work.
import { existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { dir, outRoot, shellExe } from './lib.ts';

const out = outRoot();
process.env.YANKIE2E_WORK ??= join(out, 'e2e-work');
const { scenarios } = await import('./scenarios.ts');
const { startRig } = await import('./rig.ts');

// `updatereal` starts the installed product build, not the test build.
if (process.argv.slice(2).some((n) => n !== 'updatereal') && !existsSync(shellExe))
  throw new Error(
    'build the shell first: cargo build --release --features test-run --target-dir target/test-run in src-tauri',
  );
const names = process.argv.slice(2);
if (names.length === 0 || names.some((n) => !(n in scenarios))) {
  console.info(`scenarios: ${Object.keys(scenarios).join(', ')}`);
  process.exit(2);
}
mkdirSync(join(out, 'results'), { recursive: true });
const log = (line: string) => {
  console.info(line);
};
const rig = await startRig(log);
let failed = 0;
try {
  for (const name of names) {
    const scenario = scenarios[name];
    if (scenario === undefined) continue;
    const started = Date.now();
    const result: Record<string, unknown> = {
      scenario: name,
      started: new Date(started).toISOString(),
    };
    try {
      Object.assign(
        result,
        await scenario({
          rig,
          out: dir(name),
          log: (l) => {
            log(`[${name}] ${l}`);
          },
        }),
      );
      result.ok = true;
    } catch (error) {
      failed++;
      result.ok = false;
      result.error = error instanceof Error ? (error.stack ?? error.message) : String(error);
      console.error(`[${name}] FAILED ${String(result.error)}`);
    }
    result.seconds = (Date.now() - started) / 1000;
    writeFileSync(join(out, 'results', `${name}.json`), JSON.stringify(result, null, 2));
    log(
      `[${name}] ${result.ok === true ? 'passed' : 'failed'} in ${(result.seconds as number).toFixed(1)} s`,
    );
  }
} finally {
  await rig.stop();
}
process.exit(failed > 0 ? 1 : 0);
