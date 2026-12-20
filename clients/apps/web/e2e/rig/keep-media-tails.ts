// Plain Node (type stripping): the media logs' filtered tails of the runs left in the work root, for the CI jobs'
// tails steps when the run never reached its teardown (a hang stopped at the step's limit; m5-ci-media). Reads
// YANKIE2E_WORK (or the default work root) and writes to YANKIE2E_MEDIA_TAIL; prints, never uploads.
import { MEDIA_TAIL_VARIABLE, keepLeftMediaTails } from './run-state.ts';

if ((process.env[MEDIA_TAIL_VARIABLE] ?? '') === '') {
  console.error(`${MEDIA_TAIL_VARIABLE} is not set: nowhere to keep the tails`);
  process.exit(2);
}
const read = keepLeftMediaTails();
console.info(
  read.length === 0
    ? 'No run with a media part was left in the work root.'
    : `Kept the media logs' tails of ${String(read.length)} run(s) left in the work root.`,
);
