// The end-to-end flows of the web application against a real node (docs: e2e/README.md, the list:
// e2e/flows.md). The installed Microsoft Edge is driven through its channel; no browser is ever
// downloaded (no `playwright install`; the packages carry no install script).
import { join } from 'node:path';
import { defineConfig } from '@playwright/test';
import { workRoot } from './rig/paths.ts';

const trace = process.env.YANKIE2E_TRACE === '1';

export default defineConfig({
  testDir: './flows',
  testMatch: '**/*.flow.ts',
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
  reporter: [['list']],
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
