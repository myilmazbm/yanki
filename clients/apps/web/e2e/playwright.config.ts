// The end-to-end flows of the web application against a real node (docs: e2e/README.md, the list:
// e2e/flows.md). The installed Microsoft Edge is driven through its channel; no browser is ever
// downloaded (no `playwright install`; the packages carry no install script).
import { join } from 'node:path';
import { defineConfig } from '@playwright/test';
import { FLOWS_VARIABLE, flowSelection, mediaFlowFiles } from './rig/flow-selection.ts';
import { mediaSkipReason } from './rig/media.ts';
import { workRoot } from './rig/paths.ts';

const trace = process.env.YANKIE2E_TRACE === '1';

// Every flow, or with YANKIE2E_FLOWS=media the media flows only (rig/flow-selection.ts; the CI media job). The
// media files are read in both cases: a flow that uses the media node without skipping on mediaSkipReason() stops
// the run before it starts. A media-only run without the binary would skip everything and pass: refused.
const flowsDir = join(import.meta.dirname, 'flows');
const mediaFlows = mediaFlowFiles(flowsDir);
const selection = flowSelection();
if (selection === 'media') {
  const skip = mediaSkipReason();
  if (skip !== null) throw new Error(`${FLOWS_VARIABLE}=media runs the media flows only: ${skip}`);
  if (mediaFlows.length === 0) throw new Error(`${FLOWS_VARIABLE}=media: no media flow found`);
}

export default defineConfig({
  testDir: './flows',
  testMatch: selection === 'media' ? mediaFlows.map((name) => `**/${name}`) : '**/*.flow.ts',
  // The rig: builds, an own LocalDB instance, the seeded users, one node (rig/global-setup.ts).
  globalSetup: './rig/global-setup.ts',
  // Outside the checkout (the work root): screenshots and the node log of the last run.
  outputDir: join(workRoot(), 'results', 'flows'),
  // One node and a machine shared with other builds: flows run one after the other.
  workers: 1,
  fullyParallel: false,
  forbidOnly: process.env.CI !== undefined,
  retries: 0,
  timeout: 90_000,
  expect: { timeout: 15_000 },
  // In the run of every flow, a test skipped for want of the media server outside a media flow file fails the run
  // (rig/media-skip-guard.ts): the media job would never select it.
  reporter:
    selection === 'all'
      ? [['list'], ['./rig/media-skip-guard.ts', { mediaFlows }]]
      : [['list']],
  use: {
    channel: 'msedge',
    headless: true,
    viewport: { width: 1280, height: 800 },
    locale: 'tr-TR',
    timezoneId: 'Europe/Istanbul',
    // A trace holds the session cookie and every request: only on request, never uploaded.
    trace: trace ? 'retain-on-failure' : 'off',
    screenshot: 'only-on-failure',
    actionTimeout: 15_000,
  },
});
