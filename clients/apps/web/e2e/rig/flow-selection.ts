// Which flow files a run takes (m5-ci-media). Two CI jobs share the flows: the web flows' job runs every file
// without a media server binary (the media flows skip themselves there, one line each), and the media job runs the
// media flows, and only those, with the binary (`YANKIE2E_FLOWS=media`).
//
// A flow file is a media flow when it skips itself on `mediaSkipReason()` (rig/media.ts): the same line that makes
// it skip in the first job selects it for the second, so there is one marker and no list to keep. No media flow can
// be in neither job: a file without the marker runs in the first job, where the media part cannot start (no binary)
// and a flow that asks for it fails with that reason; a file that uses the media node directly or reads the binary's
// variable without the marker is refused here, before any flow runs, in both jobs; and a test that skips for want of
// the binary (its skip text names the variable, as mediaSkipReason()'s does) in a file without the marker, which
// this scan cannot see when the skip comes from a helper, fails the first job after the run (rig/media-skip-guard.ts).
// What neither sees: a helper that skips on the variable with a text that does not name it.
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';

/** The variable that selects the media flows: `media`, or unset (or empty) for every flow. */
export const FLOWS_VARIABLE = 'YANKIE2E_FLOWS';

/** The marker: the file skips itself when the media part cannot run. */
const MARKER = /\bmediaSkipReason\s*\(\s*\)/;

/**
 * A direct use of the media node or the media server in a flow file (the person or server view on the media node,
 * the fixture's `media.node()`, the rig's media calls, the binary's variable). A file with one of these needs the
 * marker.
 */
const DIRECT_USE =
  /node:\s*'media'|,\s*'media'\s*\)|\bmedia\.node\s*\(|\bmediaRig\s*\(|\brestartLiveKit\s*\(|\bliveKitRooms\s*\(|\bLIVEKIT_VARIABLE\b|\bYANKIE2E_LIVEKIT\b/;

/** The selection a run makes: every flow, or the media flows only. */
export type FlowSelection = 'all' | 'media';

/** The selection `YANKIE2E_FLOWS` asks for; any other value than `media` or nothing is refused. */
export function flowSelection(): FlowSelection {
  const value = (process.env[FLOWS_VARIABLE] ?? '').trim();
  if (value === '') return 'all';
  if (value === 'media') return 'media';
  throw new Error(`${FLOWS_VARIABLE} must be 'media' or unset, not '${value}'`);
}

/**
 * The media flow files in `flowsDir` (file names, sorted). Throws when a flow file uses the media node without the
 * marker: it would not be selected for the media job.
 */
export function mediaFlowFiles(flowsDir: string): string[] {
  const media: string[] = [];
  const unmarked: string[] = [];
  for (const name of readdirSync(flowsDir)
    .filter((f) => f.endsWith('.flow.ts'))
    .sort()) {
    const source = readFileSync(join(flowsDir, name), 'utf8');
    if (MARKER.test(source)) media.push(name);
    else if (DIRECT_USE.test(source)) unmarked.push(name);
  }
  if (unmarked.length > 0)
    throw new Error(
      `flow files use the media node but do not skip on mediaSkipReason() (e2e/README.md, "Gerçek medya"), so the media job would not run them: ${unmarked.join(', ')}`,
    );
  return media;
}
