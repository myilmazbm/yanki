// node watchdog.ts <runDir> <ownerPid>
// Started detached by the rig. When the test runner dies without its teardown (killed, crashed),
// this removes what the run created; when the teardown finishes first, it just exits.
import { setTimeout as sleep } from 'node:timers/promises';
import { cleanUp, isAlive, readState } from './run-state.ts';

const [runDir, ownerText] = process.argv.slice(2);
const owner = Number(ownerText);
if (runDir === undefined || !Number.isInteger(owner)) process.exit(2);

for (;;) {
  const state = readState(runDir);
  if (state === null || state.done === true) process.exit(0);
  if (!isAlive(owner)) {
    // Give a teardown that is still finishing a moment, then clean up whatever is left.
    await sleep(2_000);
    await cleanUp(runDir);
    process.exit(0);
  }
  await sleep(1_000);
}
