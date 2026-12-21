// What the global setup hands the test workers: the run folder (in an environment variable) and,
// in it, the node's address. The session tokens are derived in each process from the run secret
// (`YANKILOAD_RUN_SECRET`, inherited), the same way the seed tool derived their hashes
// (server/tools/Shared/LoadSessionTokens.cs); they are never written or printed.
import { createHmac } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

/** Seeded users; each flow uses its own (`flows/people.ts`), user 0 is the administrator. */
export const RIG_USERS = 143;

/** Not `YANKI_`: the node maps those into its configuration. */
export const RUN_DIR_VARIABLE = 'YANKIE2E_RUN_DIR';

export interface RigInfo {
  /** The node's origin, its `PublicUrl`. */
  readonly baseUrl: string;
  readonly runDir: string;
  /** The folder of the web build the node serves (a copy of the run's own). */
  readonly webDir: string;
  readonly instance: string;
  /**
   * The test node's origin (m4-web-files): the product's composition with a fake scanner, on a
   * database of its own with the same seeded users and sessions; the file flows that need a
   * "clean" or "harmful" verdict run there.
   */
  readonly testNodeUrl: string;
  /**
   * The test node's verdict hold (`server/tools/Yanki.TestNode`, `--scan-hold-file`): while this
   * file exists its fake scanner gives no verdict (flows/fixtures.ts, `verdicts.hold()` and
   * `verdicts.release()`).
   */
  readonly scanHoldFile: string;
  /**
   * The M3 web build (`rig/old-build.ts`, `M3_COMMIT`) for the upgrade flow (A16), or why it could
   * not be built: that flow fails with the reason, the others run.
   */
  readonly m3Web: { readonly dir: string } | { readonly error: string };
}

export function writeRigInfo(info: RigInfo): void {
  writeFileSync(join(info.runDir, 'rig.json'), JSON.stringify(info, null, 2));
}

export function readRigInfo(): RigInfo {
  const runDir = process.env[RUN_DIR_VARIABLE];
  if (runDir === undefined || runDir === '')
    throw new Error(`${RUN_DIR_VARIABLE} is not set: run the flows through playwright.config.ts`);
  return JSON.parse(readFileSync(join(runDir, 'rig.json'), 'utf8')) as RigInfo;
}

/**
 * The session token of seeded user `ordinal` (base64url HMAC-SHA256, docs/load-tools.md), from
 * the run secret of this process unless the caller holds it (the pilot rig, clients/tools/pilot).
 */
export function sessionToken(
  ordinal: number,
  secret: string = process.env.YANKILOAD_RUN_SECRET ?? '',
): string {
  if (secret.length < 32) throw new Error('YANKILOAD_RUN_SECRET is not set');
  return createHmac('sha256', secret)
    .update(`yanki-load-session/v1/${String(ordinal)}`, 'ascii')
    .digest('base64url');
}

/** Name of the browser session cookie (docs/identity-sessions.md). */
export const SESSION_COOKIE = '__Host-yanki_session';
