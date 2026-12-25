// The long forms of the flows (`flows/*.long.ts`): experiments that wait for minutes and record what they see.
// They are in no standard run and no CI job: the standard configuration (../playwright.config.ts) and the media
// selection (flow-selection.ts) take `*.flow.ts` only, and nothing but this file names `*.long.ts`. By hand, with
// the media server (../README.md, "Gerçek medya"), from clients/apps/web:
//   pnpm exec playwright test -c e2e/rig/long.config.ts [-g <title>]
// The device trial (flows/device-pairs.long.ts) takes hours: it is skipped unless its own variables ask for it.
import { join } from 'node:path';
import type { PlaywrightTestConfig } from '@playwright/test';
import type { DrawingOption } from '../flows/fixtures.ts';
import standard from '../playwright.config.ts';
import { workRoot } from './paths.ts';

// Playwright empties the output folder when a run starts: each run gets its own, named after its start, so the next
// run (another `-g`) deletes no record. The workers read this file too and take the name from the environment.
process.env.YANKIE2E_LONG_RUN ??= new Date().toISOString().slice(0, 19).replaceAll(/[-:]/g, '');

export default {
  ...standard,
  testDir: '../flows',
  testMatch: '**/*.long.ts',
  globalSetup: './global-setup.ts',
  outputDir: join(workRoot(), 'results', 'long', process.env.YANKIE2E_LONG_RUN),
  reporter: [['list']],
  // They record what they see: the browsers keep the graphics path the records were made with (flows/fixtures.ts).
  use: { ...standard.use, drawing: 'hardware' },
  // A test's folder is kept whatever its end: it holds the record.
  preserveOutput: 'always',
} satisfies PlaywrightTestConfig<object, DrawingOption>;
