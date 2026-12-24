// The long forms of the flows (`flows/*.long.ts`): experiments that wait for minutes and record what they see.
// They are in no standard run and no CI job: the standard configuration (../playwright.config.ts) and the media
// selection (flow-selection.ts) take `*.flow.ts` only, and nothing but this file names `*.long.ts`. By hand, with
// the media server (../README.md, "Gerçek medya"), from clients/apps/web:
//   pnpm exec playwright test -c e2e/rig/long.config.ts [-g <title>]
import { join } from 'node:path';
import standard from '../playwright.config.ts';
import { workRoot } from './paths.ts';

export default {
  ...standard,
  testDir: '../flows',
  testMatch: '**/*.long.ts',
  globalSetup: './global-setup.ts',
  outputDir: join(workRoot(), 'results', 'long'),
  reporter: [['list']],
  // An output folder is kept whatever the end: it holds the record.
  preserveOutput: 'always',
} satisfies typeof standard;
