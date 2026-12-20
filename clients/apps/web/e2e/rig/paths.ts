// Where the rig finds the checkout and keeps its runs. Plain Node (type stripping), no Playwright:
// the web measurement script (clients/tools/web-perf) imports the build from here too.
import { createHash } from 'node:crypto';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

/** clients/apps/web */
export const webRoot = resolve(import.meta.dirname, '../..');
/** clients */
export const clientsRoot = resolve(webRoot, '../..');
/** The repository root (server/, clients/, api/). */
export const repoRoot = resolve(clientsRoot, '..');

/**
 * Folder of every run and of the reusable builds: `YANKIE2E_WORK`, else the checkout's own
 * `<temp>/yanki-web-e2e-<checkout>` (the first 12 hex digits of the SHA-256 of the checkout's
 * path, lower-cased): two checkouts on one machine never share a kept build. Never under
 * ProgramData, never in the checkout.
 */
export function workRoot(): string {
  const configured = process.env.YANKIE2E_WORK;
  if (configured !== undefined && configured !== '') return resolve(configured);
  const checkout = createHash('sha256').update(repoRoot.toLowerCase()).digest('hex').slice(0, 12);
  return join(tmpdir(), `yanki-web-e2e-${checkout}`);
}
