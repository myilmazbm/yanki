// Where the rig finds the checkout and keeps its runs. Plain Node (type stripping), no Playwright:
// the web measurement script (clients/tools/web-perf) imports the build from here too.
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

/** clients/apps/web */
export const webRoot = resolve(import.meta.dirname, '../..');
/** clients */
export const clientsRoot = resolve(webRoot, '../..');
/** The repository root (server/, clients/, api/). */
export const repoRoot = resolve(clientsRoot, '..');

/**
 * Folder of every run and of the reusable builds: `YANKIE2E_WORK`, else `<temp>/yanki-web-e2e`.
 * Never under ProgramData, never in the checkout.
 */
export function workRoot(): string {
  const configured = process.env.YANKIE2E_WORK;
  return configured !== undefined && configured !== ''
    ? resolve(configured)
    : join(tmpdir(), 'yanki-web-e2e');
}
