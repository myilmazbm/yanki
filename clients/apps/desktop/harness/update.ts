// The update round (docs/m4-plan.md T5, T6; README "Güncelleme turu"): releases signed by a key made in memory for the
// run, published on the run's node with `yanki updates publish | withdraw`, and the shell's answers.
//
// `update` (this machine, the test build): the positive case up to the hand-over to the installer (the test build's
// installer records the command instead of running it; the package's Authenticode check is replaced by
// `--test-update-trust-package`, because a signed package exists only on the CI runner), the same over the second
// path (`--test-update-no-devtools`: WinHTTP), the start after an update, and the refusals: a changed package,
// another signer (a file this machine already has, validly signed by somebody else, with the real check), an older
// sequence replayed, a withdrawn release, a manifest for another product, a key the shell does not trust; IT's
// per-machine copy, which downloads nothing; and an older version offered as the newest, refused under its own reason. How the installer ends while the shell watches it (the test build's
// installer ends with the code `--test-update-installer-exit` gives, or keeps running): 1618 keeps the application and
// the package and hands it over again later; 1625 keeps the application, says "failed" and offers one more try in the
// tray menu, once a day.
//
// `updatereal` (a CI runner only, where installing is allowed): the real installation, the real signatures and the
// real installer (exit line 5): version A installed for the runner's user and signed in, refusals, the installer
// refusing under a machine policy, the update to B with the session and the local data kept, and an older version
// offered to B; the envelopes of the trusted key written by `yanki updates sign` with the key Windows holds. Its
// inputs and cases: `updateReal` below.
import { createHash, generateKeyPairSync, randomBytes, sign } from 'node:crypto';
import type { KeyObject } from 'node:crypto';
import { existsSync, readFileSync, readdirSync, rmSync, writeFileSync, mkdirSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { spawn } from 'node:child_process';
import type { Page } from 'playwright-core';
import { freePort } from '../../web/e2e/rig/server.ts';
import {
  attach,
  desktopRoot,
  expect,
  profileProcesses,
  readLog,
  waitUntil,
  withShell,
} from './lib.ts';
import type { Entry, Shell } from './lib.ts';
import { SESSION_COOKIE, SESSION_HOURS } from './rig.ts';
import type { Context } from './scenarios.ts';
import { sessionTag } from './servers.ts';

const sha256 = (bytes: Buffer) => createHash('sha256').update(bytes).digest('hex');
const PACKAGE_PREFIX = '/updates/desktop/packages/';
const MANIFEST = '/updates/desktop/manifest';

/** A P-256 key made in memory: its SubjectPublicKeyInfo (the shell's `--test-update-key`) and its `keyId`. */
export interface UpdateKey {
  readonly privateKey: KeyObject;
  readonly spki: Buffer;
  readonly keyId: string;
}

export function makeKey(): UpdateKey {
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  return keyOf(privateKey, publicKey.export({ type: 'spki', format: 'der' }));
}

function keyOf(privateKey: KeyObject, spki: Buffer): UpdateKey {
  return { privateKey, spki, keyId: sha256(spki).slice(0, 16) };
}

export interface Release {
  readonly version: string;
  readonly bytes: Buffer;
  readonly publishedAt: string;
}

/** The canonical manifest `yanki updates sign` writes (key order, no white space). */
export function manifest(
  sequence: number,
  offer: Release | null,
  product = 'yanki-desktop',
): Buffer {
  const body: Record<string, unknown> = {
    format: 1,
    product,
    platform: 'windows-x64',
    channel: 'stable',
    sequence: String(sequence),
  };
  if (offer !== null) {
    body.version = offer.version;
    body.package = {
      path: `${PACKAGE_PREFIX}${offer.version}`,
      size: String(offer.bytes.length),
      sha256: sha256(offer.bytes),
    };
    body.publishedAt = offer.publishedAt;
  }
  return Buffer.from(JSON.stringify(body), 'utf8');
}

/** The route's envelope, and the envelope file `publish` reads (the same plus `publicKey`). */
export function envelope(key: UpdateKey, bytes: Buffer): { served: Buffer; file: Buffer } {
  const signature = sign('sha256', bytes, { key: key.privateKey, dsaEncoding: 'ieee-p1363' });
  const served = {
    format: 1,
    keyId: key.keyId,
    manifest: bytes.toString('base64'),
    signature: signature.toString('base64'),
  };
  return {
    served: Buffer.from(JSON.stringify(served)),
    file: Buffer.from(JSON.stringify({ ...served, publicKey: key.spki.toString('base64') }) + '\n'),
  };
}

const json = (body: Buffer) => ({ status: 200, body, type: 'application/json' });

/** A file this machine already has, with an embedded signature by somebody else: WebView2's own executable. */
function signedByAnother(): string {
  const base = join(
    process.env['ProgramFiles(x86)'] ?? 'C:\\Program Files (x86)',
    'Microsoft',
    'EdgeWebView',
    'Application',
  );
  for (const name of readdirSync(base)) {
    const file = join(base, name, 'msedgewebview2.exe');
    if (existsSync(file)) return file;
  }
  throw new Error('no WebView2 runtime under Program Files (x86)');
}

const ofKind = (shell: Shell, kind: string) => shell.entries().filter((e) => e.kind === kind);

/** Waits for the look to end: a refusal, nothing to install, a hand-over, or a state that stops. */
async function lookEnds(shell: Shell, timeoutMs = 90_000): Promise<Entry> {
  const ends = new Set([
    'update.refused',
    'update.current',
    'update.handed-over',
    'update.not-installing',
    'update.store-failed',
    'update.offer-changed',
  ]);
  let hit: Entry | undefined;
  await waitUntil(
    'the look ended',
    () => {
      hit = shell.entries().find((e) => ends.has(e.kind));
      return hit !== undefined;
    },
    timeoutMs,
  );
  if (hit === undefined) throw new Error('unreachable');
  return hit;
}

export async function updateRound(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const key = makeKey();
  const stranger = makeKey();
  const trusted = [`Yanki:Updates:TrustedKeyIds:0=${key.keyId}`];
  const files = join(ctx.out, 'files');
  mkdirSync(files, { recursive: true });
  const write = (name: string, bytes: Buffer) => {
    const path = join(files, name);
    writeFileSync(path, bytes);
    return path;
  };
  const publish = async (sequence: number, release: Release, packagePath?: string) => {
    const env = envelope(key, manifest(sequence, release));
    const r = await rig.cli(
      [
        'updates',
        'publish',
        '--envelope',
        write(`envelope-${String(sequence)}.json`, env.file),
        '--package',
        packagePath ?? write(`package-${release.version}.bin`, release.bytes),
      ],
      trusted,
    );
    expect(r.code === 0, `publish ${release.version} failed:\n${r.output}`);
    return env;
  };
  const now = () => new Date().toISOString();
  const data = join(ctx.out, 'shell');
  rmSync(data, { recursive: true, force: true });
  const base = [
    '--test-installed-url',
    `${rig.front.origin}/`,
    '--test-update-key',
    key.spki.toString('base64'),
    '--test-update-first-look-ms',
    '0',
  ];
  const results: Record<string, unknown> = { keyId: key.keyId };
  const run = async (
    name: string,
    extra: readonly string[],
    body: (shell: Shell) => Promise<Record<string, unknown>>,
    folder = data,
  ) => {
    ctx.log(name);
    const outcome = await withShell({ name, data: folder, args: [...base, ...extra] }, body);
    results[name] = outcome;
  };
  const user = ['--test-update-install-kind', 'user'];

  // 1. The positive case, first path: signed, published, downloaded through WebView2, handed over.
  const a: Release = {
    version: '0.2.0',
    bytes: Buffer.from(randomish(1024 * 1024)),
    publishedAt: now(),
  };
  const envA = await publish(1, a);
  const handOver = async (shell: Shell, route: string) => {
    const end = await lookEnds(shell);
    expect(end.kind === 'update.handed-over', `expected a hand-over, got ${JSON.stringify(end)}`);
    const recorded = ofKind(shell, 'update.installer-recorded')[0];
    expect(recorded !== undefined, 'the installer was not given the package');
    const argv = recorded.args as string[];
    expect(
      String(recorded.program).toLowerCase().endsWith('\\system32\\msiexec.exe'),
      'not msiexec by its full path',
    );
    expect(
      argv[0] === '/i' && argv.slice(2).join(' ') === '/qn /norestart RELAUNCH=1',
      `arguments ${argv.join(' ')}`,
    );
    const msi = argv[1] ?? '';
    expect(
      msi.toLowerCase() === join(shell.data, 'updates', 'yanki-desktop-update.msi').toLowerCase(),
      `file ${msi}`,
    );
    expect(
      sha256(readFileSync(msi)) === sha256(a.bytes),
      'the file handed over is not the signed package',
    );
    const manifestRoute = ofKind(shell, 'update.manifest')[0]?.route;
    const packageRoute = ofKind(shell, 'update.package').find((e) => e.route !== undefined)?.route;
    expect(
      manifestRoute === route && packageRoute === route,
      `routes ${String(manifestRoute)} ${String(packageRoute)}`,
    );
    // The shell exits so the installer can replace its files.
    await waitUntil(
      'the shell exited after the hand-over',
      () => shell.exitCode() !== null,
      30_000,
    );
    return {
      route,
      msiSha256: sha256(readFileSync(msi)),
      states: ofKind(shell, 'update.state').map((e) => e.state),
    };
  };
  await run('positive', [...user, '--test-update-trust-package'], (shell) =>
    handOver(shell, 'devtools'),
  );

  // 2. The second path: the DevTools method fails, WinHTTP takes over with the same checks.
  const fallbackData = join(ctx.out, 'shell-fallback');
  rmSync(fallbackData, { recursive: true, force: true });
  await run(
    'fallback',
    [...user, '--test-update-trust-package', '--test-update-no-devtools'],
    async (shell) => ({
      ...(await handOver(shell, 'winhttp')),
      firstPathError: ofKind(shell, 'update.manifest')[0]?.firstPathError,
    }),
    fallbackData,
  );

  // 2b. The installation did not happen (the same version starts again): the page is told at once, nothing is
  // downloaded and nothing is handed over again for that package (the lead's rule 2).
  await run(
    'failedonce',
    [...user, '--test-update-trust-package'],
    async (shell) => {
      const failed = await shell.waitFor('update.state', (e) => e.state === 'failed');
      const end = await lookEnds(shell);
      expect(
        end.kind === 'update.not-installing',
        `after a failed installation: ${JSON.stringify(end)}`,
      );
      expect(
        ofKind(shell, 'update.package').length === 0,
        'the failed package was downloaded again',
      );
      expect(ofKind(shell, 'update.installer-recorded').length === 0, 'handed over again');
      return { state: failed.state, version: failed.version };
    },
    fallbackData,
  );

  // 2c. Withdrawn while the verified package waited for a quiet moment: the manifest fetched again just before the
  // hand-over (a withdrawal, a higher sequence without an offer) stops it, and the package is removed.
  const waitData = join(ctx.out, 'shell-wait');
  rmSync(waitData, { recursive: true, force: true });
  const pulled = envelope(key, manifest(2, null));
  let manifestLooks = 0;
  rig.front.intercept = (path) => {
    if (path !== MANIFEST) return undefined;
    manifestLooks += 1;
    return manifestLooks === 1 ? undefined : json(pulled.served);
  };
  await run(
    'withdrawnwhilewaiting',
    [...user, '--test-update-trust-package'],
    async (shell) => {
      const end = await lookEnds(shell);
      expect(
        end.kind === 'update.offer-changed',
        `withdrawn while waiting: ${JSON.stringify(end)}`,
      );
      expect(
        ofKind(shell, 'update.installer-recorded').length === 0,
        'handed over a withdrawn release',
      );
      expect(
        !existsSync(join(shell.data, 'updates', 'yanki-desktop-update.msi')),
        'the withdrawn package was kept',
      );
      return { manifestLooks, states: ofKind(shell, 'update.state').map((e) => e.state) };
    },
    waitData,
  );
  rig.front.intercept = null;

  const savedAttempt = (folder: string) =>
    (JSON.parse(readFileSync(join(folder, 'update-state.json'), 'utf8')) as Record<string, unknown>)
      .attempt as Record<string, unknown> | undefined;
  const retryRun = 3000;

  // 2d. Another installation is running (the installer ends with 1618 while the shell watches it): the application
  // stays open, the verified package is kept, the attempt is not counted, and the package is handed over again at a
  // later look (here after the test's interval instead of fifteen minutes), without a second download.
  const busyData = join(ctx.out, 'shell-busy');
  rmSync(busyData, { recursive: true, force: true });
  await run(
    'busy',
    [
      ...user,
      '--test-update-trust-package',
      '--test-update-installer-exit',
      '1618',
      '--test-update-busy-retry-ms',
      String(retryRun),
    ],
    async (shell) => {
      const busy = await shell.waitFor('update.install-busy', () => true, 90_000);
      await shell.waitFor('update.state', (e) => e.state === 'ready' && e.t >= busy.t);
      expect(shell.exitCode() === null, 'the shell quit after a 1618');
      expect(savedAttempt(shell.data) === undefined, 'the 1618 attempt was counted');
      expect(
        existsSync(join(shell.data, 'updates', 'yanki-desktop-update.msi')),
        'the verified package was not kept',
      );
      const running = await shell.waitFor('update.installer-running', () => true, 60_000);
      const handed = ofKind(shell, 'update.installer-recorded');
      expect(handed.length === 2, `hand-overs: ${String(handed.length)}`);
      const again = handed[1]?.t ?? 0;
      expect(again - busy.t >= retryRun, `handed over again after ${String(again - busy.t)} ms`);
      const packages = ofKind(shell, 'update.package');
      expect(
        packages.length === 2 && packages[1]?.cached === true,
        `downloads: ${JSON.stringify(packages)}`,
      );
      await waitUntil(
        'the shell exited after the hand-over',
        () => shell.exitCode() !== null,
        30_000,
      );
      return { busyMs: busy.ms, retriedAfterMs: again - busy.t, installerMs: running.ms };
    },
    busyData,
  );

  // 2e. Refused before anything was installed (1625, forbidden by policy): the application stays open, the state is
  // "failed" with the code, and the tray menu offers one more try; the user's choice hands the package over again.
  const refusedData = join(ctx.out, 'shell-refused');
  rmSync(refusedData, { recursive: true, force: true });
  const hasRetry = (e: Entry) => (e.items as string[]).includes('update-retry');
  await run(
    'refused',
    [...user, '--test-update-trust-package', '--test-update-installer-exit', '1625'],
    async (shell) => {
      const refused = await shell.waitFor('update.install-refused', () => true, 90_000);
      expect(refused.code === 1625, `code ${String(refused.code)}`);
      await shell.waitFor('update.state', (e) => e.state === 'failed');
      await shell.waitFor('tray.menu', hasRetry);
      expect(shell.exitCode() === null, 'the shell quit after a refusal');
      const attempt = savedAttempt(shell.data);
      expect(attempt?.code === 1625 && attempt.count === 1, `attempt ${JSON.stringify(attempt)}`);
      expect((await shell.second(['--test-tray-item', 'update-retry'])) === 0, 'second launch');
      const chosen = await shell.waitFor('test.tray-item');
      expect(chosen.present === true, 'the menu did not have the item');
      const retry = await shell.waitFor('update.user-retry');
      expect(retry.accepted === true, `user retry ${JSON.stringify(retry)}`);
      await shell.waitFor('tray.menu', (e) => e.t >= retry.t && !hasRetry(e));
      await shell.waitFor('update.installer-running', () => true, 60_000);
      await waitUntil(
        'the shell exited after the hand-over',
        () => shell.exitCode() !== null,
        30_000,
      );
      const after = savedAttempt(shell.data);
      expect(after?.count === 2 && after.granted === false, `attempt ${JSON.stringify(after)}`);
      return { code: refused.code, count: after.count };
    },
    refusedData,
  );

  // 2f. The same version starts again (the user's try failed as well): "failed", but not twice in a day: the menu
  // has no item, choosing it does nothing, and nothing is handed over.
  await run(
    'refusedagain',
    [...user, '--test-update-trust-package'],
    async (shell) => {
      await shell.waitFor('update.state', (e) => e.state === 'failed');
      const end = await lookEnds(shell);
      expect(end.kind === 'update.not-installing', `look: ${JSON.stringify(end)}`);
      expect(!ofKind(shell, 'tray.menu').some(hasRetry), 'offered twice in a day');
      expect((await shell.second(['--test-tray-item', 'update-retry'])) === 0, 'second launch');
      const chosen = await shell.waitFor('test.tray-item');
      expect(chosen.present === false, 'the menu had the item');
      await sleep(1000);
      expect(ofKind(shell, 'update.user-retry').length === 0, 'a retry was taken');
      expect(ofKind(shell, 'update.installer-recorded').length === 0, 'handed over again');
      return { menu: ofKind(shell, 'tray.menu').map((e) => e.items) };
    },
    refusedData,
  );

  // 3. The installer started the new version: the hand-over is recorded as applied, the page is told "updated", and
  // the hand-over was made while the window was hidden, so the new version starts in the tray.
  await run(
    'afterupdate',
    ['--after-update', '--test-update-version', '0.2.0', ...user],
    async (shell) => {
      const applied = await shell.waitFor('update.applied');
      const start = ofKind(shell, 'update.start')[0];
      expect(start?.background === true, `not started in the tray: ${JSON.stringify(start)}`);
      const updated = await shell.waitFor('update.state', (e) => e.state === 'updated');
      const saved = JSON.parse(readFileSync(join(data, 'update-state.json'), 'utf8')) as Record<
        string,
        unknown
      >;
      expect(saved.attempt === undefined, 'the attempt was not cleared');
      expect(!existsSync(join(data, 'updates')), 'the package folder was not removed');
      return { applied: applied.version, state: updated.state };
    },
  );

  // The refusals (a running version 0.1.0 again, the real package check unless said otherwise).
  const refusal = async (name: string, extra: readonly string[], reason: string) =>
    run(name, extra, async (shell) => {
      const end = await lookEnds(shell);
      expect(
        end.kind === 'update.refused' && String(end.reason).startsWith(reason),
        `${name}: ${JSON.stringify(end)}`,
      );
      expect(
        ofKind(shell, 'update.installer-recorded').length === 0,
        `${name}: the installer was given something`,
      );
      return { step: end.step, reason: end.reason };
    });

  // 4. A changed package (one byte, same length): refused on its SHA-256 before anything else reads it.
  rig.front.intercept = (path) => {
    if (path !== `${PACKAGE_PREFIX}0.2.0`) return undefined;
    const changed = Buffer.from(a.bytes);
    changed[1000] = (changed[1000] ?? 0) ^ 1;
    return { status: 200, body: changed, type: 'application/octet-stream' };
  };
  await refusal('changedpackage', [...user, '--test-update-trust-package'], 'sha256');
  rig.front.intercept = null;

  // 5. Another signer: a release whose package is validly signed by somebody else, with the real Authenticode check
  // and a pinned signer that is not that one.
  const foreign = signedByAnother();
  const b: Release = { version: '0.3.0', bytes: readFileSync(foreign), publishedAt: now() };
  const envB = await publish(2, b, foreign);
  await refusal('othersigner', [...user, '--test-update-signer', 'ab'.repeat(32)], 'signer');

  // 6. An older sequence replayed (the first release's envelope, after the shell accepted the second).
  rig.front.intercept = (path) => (path === MANIFEST ? json(envA.served) : undefined);
  await refusal('replay', [...user, '--test-update-trust-package'], 'sequence');
  rig.front.intercept = null;

  // 7. A withdrawn release: the withdrawal (a higher sequence, no offer) is accepted; afterwards the withdrawn
  // release's own envelope is refused.
  const withdrawal = envelope(key, manifest(3, null));
  const w = await rig.cli(
    ['updates', 'withdraw', '0.3.0', '--envelope', write('envelope-3.json', withdrawal.file)],
    trusted,
  );
  expect(w.code === 0, `withdraw failed:\n${w.output}`);
  const gone = await fetch(`${rig.nodeUrl}${PACKAGE_PREFIX}0.3.0`);
  expect(gone.status === 404, `the withdrawn package answers ${String(gone.status)}`);
  await run('withdrawn', [...user, '--test-update-trust-package'], async (shell) => {
    const end = await lookEnds(shell);
    expect(end.kind === 'update.current', `withdrawal: ${JSON.stringify(end)}`);
    return { accepted: ofKind(shell, 'update.sequence')[0]?.sequence };
  });
  rig.front.intercept = (path) => (path === MANIFEST ? json(envB.served) : undefined);
  await refusal('withdrawnreplay', [...user, '--test-update-trust-package'], 'sequence');

  // 8. A manifest for another product, signed by the trusted key; 9. one signed by a key the shell does not know.
  const otherProduct = envelope(key, manifest(9, { ...a, version: '0.9.0' }, 'yanki-other'));
  rig.front.intercept = (path) => (path === MANIFEST ? json(otherProduct.served) : undefined);
  await refusal(
    'otherproduct',
    [...user, '--test-update-trust-package'],
    'product, platform or channel',
  );
  const unknown = envelope(stranger, manifest(9, { ...a, version: '0.9.0' }));
  rig.front.intercept = (path) => (path === MANIFEST ? json(unknown.served) : undefined);
  await refusal('unknownkey', [...user, '--test-update-trust-package'], 'unknown key');
  rig.front.intercept = null;

  // 10. IT's per-machine copy: a newer release is announced, nothing is downloaded.
  const c: Release = {
    version: '0.4.0',
    bytes: Buffer.from(randomish(64 * 1024)),
    publishedAt: now(),
  };
  await publish(4, c);
  const since = Date.now();
  await run(
    'machine',
    ['--test-update-install-kind', 'machine', '--test-update-trust-package'],
    async (shell) => {
      const state = await shell.waitFor('update.state', (e) => e.state === 'available', 90_000);
      const packages = rig.front.requests.filter(
        (r) => r.at >= since && r.path.startsWith(PACKAGE_PREFIX),
      );
      expect(packages.length === 0, 'the per-machine copy requested a package');
      expect(ofKind(shell, 'update.package').length === 0, 'the per-machine copy downloaded');
      return { state: state.state, version: state.version };
    },
  );

  // 11. An older version offered as the newest (a desktop already on 0.5.0 sees 0.4.0's valid envelope): refused
  // under its own reason with both versions, not "up to date"; nothing is requested or handed over, the state is idle.
  const olderSince = Date.now();
  await run(
    'olderversion',
    ['--test-update-version', '0.5.0', ...user, '--test-update-trust-package'],
    async (shell) => {
      const end = await lookEnds(shell);
      expect(
        end.kind === 'update.refused' &&
          end.step === 'manifest' &&
          end.reason === 'older than the running version' &&
          end.offered === '0.4.0' &&
          end.running === '0.5.0',
        `olderversion: ${JSON.stringify(end)}`,
      );
      const packages = rig.front.requests.filter(
        (r) => r.at >= olderSince && r.path.startsWith(PACKAGE_PREFIX),
      );
      expect(packages.length === 0, 'a package was requested');
      expect(
        ofKind(shell, 'update.installer-recorded').length === 0,
        'the installer was given something',
      );
      expect(ofKind(shell, 'update.current').length === 0, 'also said to be up to date');
      await shell.waitFor('update.state', (e) => e.state === 'idle' && e.t >= end.t);
      const states = ofKind(shell, 'update.state').map((e) => e.state);
      return {
        step: end.step,
        reason: end.reason,
        offered: end.offered,
        running: end.running,
        states,
      };
    },
  );
  return results;
}

/** Bytes that do not compress to nothing (a stand-in package). */
export function randomish(size: number): Uint8Array {
  const out = new Uint8Array(size);
  let x = 2463534242;
  for (let i = 0; i < size; i++) {
    x ^= x << 13;
    x ^= x >>> 17;
    x ^= x << 5;
    out[i] = x & 0xff;
  }
  return out;
}

/**
 * The real round (exit line 5 of docs/m4-plan.md), on a CI runner only (`CI=true` and `DESKTOP_UPDATE_REAL=1`; it
 * installs, changes a machine policy for a moment and starts the product build). Version A (an older build of the
 * shell, signed) is installed for the runner's user and started as start at sign-in starts it (`--background`, so the
 * hand-over does not wait for a quiet moment); the release build looks 20 s to 3 min after it starts. Every envelope
 * signed by the builds' trusted key is written by the product's own command, `yanki updates sign --thumbprint`, with
 * the key Windows holds for the run (not exportable); only the unknown key's envelope is made here. In order:
 * 1. `signedin`: a seeded user of the run's node is signed in inside the installed shell (its session cookie set over
 *    WebView2's DevTools port, opened for this one start by the vendor's machine policy for additional browser
 *    arguments: see `debugPortPolicy`); the application answers as that user and opens its local database; a marker of
 *    the run is written into the origin's storage.
 * 2. `changedpackage`: a signed manifest whose package arrives with one byte changed: refused on its SHA-256.
 * 3. `unknownkey`: a manifest signed by a key the build does not trust: refused.
 * 4. `othersigner`: a package validly signed and trusted on this runner, by a certificate the build does not pin:
 *    refused by the real Authenticode check and the pin.
 * 5. `published`: B's envelope signed by `yanki updates sign` and published with `yanki updates publish`.
 * 6. `installrefused`: Windows Installer disabled by machine policy (`DisableMSI` = 2): the installer refuses at once,
 *    the five-second watch sees the real code, the application stays. The policy is removed and the attempt is
 *    forgotten (the shell's update state is deleted) before the next case.
 * 7. `positive`: A (signed in) finds B, verifies it (manifest signature, SHA-256, Authenticode and pinned signer),
 *    hands it to `msiexec` while it holds the file; A ends, either ended by Windows Installer's Restart Manager (its
 *    session-end handler, the usual way: the package sets `MSIRMSHUTDOWN=1`) or quitting after its own watch saw the
 *    installer under way (`update.installer-running`); which one is recorded; B is installed and started by the
 *    installer with `--after-update`.
 * 8. `sessionkept`: B's window, started by the installer, asks the node for its session with the same cookie and is
 *    answered as the signed-in user; nothing asked for a sign-in since `signedin`.
 * 9. `localdatakept`: B started once more with the DevTools port: the marker, the application's own database and the
 *    same user are there.
 * 10. `olderversion`: B running, a validly signed manifest with a higher sequence offers A: refused under its own
 *    reason (`update.refused` at `manifest`, "older than the running version", with both versions), not "up to date";
 *    no package is requested and nothing is handed over.
 * Then B is uninstalled. Between 6 and 7: `failingpackage` (the throw-away package that fails late, `failingPackage`)
 * and `installfailed` (A hands it over, the installation fails after A was closed, A comes back); after 10:
 * `machineclose` (a per-machine copy updated from outside: A closed in order by the installer's close request, and
 * Windows Installer's restart of B required, elevated or not, with its window shown without asking for the
 * foreground). Each case is written to `<out>/cases.json` as it ends (the job's summary reads it). A case that fails
 * stops the round; `leftAfterRound` then removes what is still installed.
 * Inputs (environment): `DESKTOP_UPDATE_MSI_A`, `DESKTOP_UPDATE_MSI_B`, `DESKTOP_UPDATE_MSI_OTHER` (B signed by the
 * other certificate), `DESKTOP_UPDATE_VERSION_A`, `DESKTOP_UPDATE_VERSION_B`, `YANKI_UPDATE_KEYS` (the public key the
 * builds trust) and `DESKTOP_CI_UPDATE_KEY` (the thumbprint of its certificate in CurrentUser\My); made by the job for
 * this run. Never on a developer's machine.
 */
export async function updateReal(ctx: Context): Promise<Record<string, unknown>> {
  expect(
    process.env.CI === 'true' && process.env.DESKTOP_UPDATE_REAL === '1',
    'updatereal runs on a CI runner only (CI=true, DESKTOP_UPDATE_REAL=1)',
  );
  try {
    return await updateRealCases(ctx);
  } finally {
    await leftAfterRound(ctx);
  }
}

/**
 * The round's own safety net, after it ended either way (a case that fails stops the round where it is, which can be
 * with A or B installed for the runner's user, or with the machine copy of the last case): every product of the
 * package's UpgradeCode still registered, per user or per machine, is removed by its product code (`msiexec /x
 * {code}`: not by a package path, because the copy installed may be the failing package, whose package code no file of
 * the run but that copy has), and the two machine policies the round sets for a moment are removed if a step left
 * them. An installation still under way (a hand-over in progress when a case failed) answers 1618: tried again for up
 * to five minutes. What it found and did is logged; a clean run logs that nothing was left. It never throws: the
 * round's own failure is the one that is reported.
 */
async function leftAfterRound(ctx: Context): Promise<void> {
  try {
    const msiA = process.env.DESKTOP_UPDATE_MSI_A ?? '';
    const listScript = join(ctx.out, 'installed-products.ps1');
    writeFileSync(
      listScript,
      String.raw`param([string] $Msi)
$ErrorActionPreference = 'Stop'
$i = New-Object -ComObject WindowsInstaller.Installer
$db = $i.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $i, @($Msi, 0))
$view = $db.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $db, @("SELECT Value FROM Property WHERE Property = 'UpgradeCode'"))
$view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
$row = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
$upgrade = [string]$row.GetType().InvokeMember('StringData', 'GetProperty', $null, $row, @(1))
$related = $i.GetType().InvokeMember('RelatedProducts', 'GetProperty', $null, $i, @($upgrade))
$count = [int]$related.GetType().InvokeMember('Count', 'GetProperty', $null, $related, $null)
for ($n = 0; $n -lt $count; $n++) { [string]$related.GetType().InvokeMember('Item', 'GetProperty', $null, $related, @($n)) }`,
    );
    // The listing's own result: `known` is false when it could not run, so that the last line never claims a clean
    // state nobody checked.
    const list = async (): Promise<{ known: boolean; codes: string[]; output: string }> => {
      const r = await command('pwsh', [
        '-NoProfile',
        '-NonInteractive',
        '-File',
        listScript,
        '-Msi',
        msiA,
      ]);
      const found = r.stdout
        .split(/\r?\n/)
        .map((l) => l.trim())
        .filter((l) => /^\{[0-9A-F-]{36}\}$/i.test(l));
      return { known: r.code === 0, codes: found, output: r.output.trim() };
    };
    const products = await list();
    if (!products.known)
      ctx.log(`clean-up: the installed products could not be listed: ${products.output}`);
    const codes = products.codes;
    // A copy still running (a case that failed before its own quit, or whose quit threw) holds its files, and the
    // removal would then need a restart (3010): it is asked to quit the way `quit` does, and stopped if it did not.
    if ((await desktopProcesses()) !== 0) await stopDesktop(ctx);
    for (const code of codes) {
      let exit = -1;
      const until = Date.now() + 5 * 60_000;
      for (;;) {
        exit = (
          await command(join(process.env.SystemRoot ?? 'C:\\Windows', 'System32', 'msiexec.exe'), [
            '/x',
            code,
            '/qn',
            '/norestart',
            '/l*v',
            join(ctx.out, `msiexec-cleanup-${code.replace(/[{}]/g, '')}.log`),
          ])
        ).code;
        if (exit !== 1618 || Date.now() > until) break;
        await sleep(10_000);
      }
      ctx.log(
        `clean-up: ${code} was still installed: msiexec /x ${String(exit)}${exit === 0 || exit === 1605 ? '' : exit === 3010 ? ' (removed; Windows wants a restart to finish it)' : ' (NOT removed)'}`,
      );
    }
    const after = codes.length === 0 ? products : await list();
    for (const [key, value] of [
      ['HKLM\\Software\\Policies\\Microsoft\\Windows\\Installer', 'DisableMSI'],
      [
        'HKLM\\SOFTWARE\\Policies\\Microsoft\\Edge\\WebView2\\AdditionalBrowserArguments',
        'yanki-desktop.exe',
      ],
    ] as const) {
      if ((await command('reg', ['query', key, '/v', value])).code === 0) {
        const removed = await command('reg', ['delete', key, '/v', value, '/f']);
        ctx.log(
          `clean-up: ${key}\\${value} was still set: removed ${removed.code === 0 ? 'yes' : 'no'}`,
        );
      }
    }
    const left = [
      (await command('reg', ['query', 'HKCU\\Software\\Yanki\\Desktop', '/v', 'InstallDir']))
        .code === 0
        ? 'a per-user InstallDir'
        : '',
      (await command('reg', ['query', 'HKLM\\SOFTWARE\\Yanki\\Desktop', '/v', 'InstallDir']))
        .code === 0
        ? 'a per-machine InstallDir'
        : '',
    ].filter((s) => s !== '');
    ctx.log(
      `clean-up: ${!products.known ? 'whether a product of the package was left installed is not known (the listing failed)' : codes.length === 0 ? 'no product of the package was left installed' : `${String(codes.length)} product(s) were left installed`}; products of the package now: ${!after.known ? 'not known (the listing failed)' : after.codes.length === 0 ? 'none' : after.codes.join(', ')}; still registered: ${left.length === 0 ? 'nothing' : left.join(', ')}; yanki-desktop.exe processes ${String(await desktopProcesses())}`,
    );
  } catch (error) {
    ctx.log(`clean-up: failed: ${error instanceof Error ? error.message : String(error)}`);
  }
}

/**
 * The clean-up's own end of a shell still running: each running copy's executable is asked to `--quit` (the
 * single-instance channel, as `quit` does), then up to 60 s for the processes to go; what is still there is stopped.
 * Logged either way; never throws past its caller's catch.
 */
async function stopDesktop(ctx: Context): Promise<void> {
  const before = await desktopProcesses();
  const paths = (
    await command('powershell.exe', [
      '-NoProfile',
      '-NonInteractive',
      '-Command',
      '@(Get-CimInstance Win32_Process -Filter "Name=\'yanki-desktop.exe\'" | ForEach-Object { $_.ExecutablePath }) | Where-Object { $_ } | Sort-Object -Unique',
    ])
  ).stdout
    .split(/\r?\n/)
    .map((l) => l.trim())
    .filter((l) => l !== '');
  for (const path of paths) await command(path, ['--quit'], 30_000);
  const until = Date.now() + 60_000;
  let left = await desktopProcesses();
  while (left !== 0 && Date.now() < until) {
    await sleep(1_000);
    left = await desktopProcesses();
  }
  let stopped = 'no';
  if (left !== 0) {
    const r = await command('powershell.exe', [
      '-NoProfile',
      '-NonInteractive',
      '-Command',
      'Stop-Process -Name yanki-desktop -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 2; @(Get-Process -Name yanki-desktop -ErrorAction SilentlyContinue).Count',
    ]);
    stopped = `yes (${r.stdout.trim()} left)`;
  }
  ctx.log(
    `clean-up: ${String(before)} yanki-desktop.exe process(es) still running before the removal: asked to quit (${String(paths.length)} executable(s)); stopped after 60 s: ${stopped}`,
  );
}

async function updateRealCases(ctx: Context): Promise<Record<string, unknown>> {
  const env = process.env;
  const need = (name: string) => {
    const v = env[name];
    expect(v !== undefined && v !== '', `${name} is not set`);
    return v;
  };
  const msiA = need('DESKTOP_UPDATE_MSI_A');
  const msiB = need('DESKTOP_UPDATE_MSI_B');
  const msiOther = need('DESKTOP_UPDATE_MSI_OTHER');
  const versionA = need('DESKTOP_UPDATE_VERSION_A');
  const versionB = need('DESKTOP_UPDATE_VERSION_B');
  const trustedSpki = need('YANKI_UPDATE_KEYS');
  const thumbprint = need('DESKTOP_CI_UPDATE_KEY');
  expect(!trustedSpki.includes(','), 'the run trusts exactly one update key');
  const trustedKeyId = sha256(Buffer.from(trustedSpki, 'base64')).slice(0, 16);
  const stranger = makeKey();
  const { rig } = ctx;
  const bytesA = readFileSync(msiA);
  const bytesB = readFileSync(msiB);
  const bytesOther = readFileSync(msiOther);
  const releaseB: Release = {
    version: versionB,
    bytes: bytesB,
    publishedAt: new Date().toISOString(),
  };
  // The seeded user who is signed in inside the installed shell, and the name the front records for that session.
  const user = 5;
  const session = sessionTag(rig.token(user));

  // The runner's account runs elevated (User Account Control off): WebView2 is documented to ignore its `WEBVIEW2_*`
  // environment variables in an elevated host, the probable cause of the first run's closed port (see
  // `debugPortPolicy`, which also says what is not explained). Said once, for whoever reads a failure below.
  const groups = await command('whoami', ['/groups', '/fo', 'csv', '/nh']);
  const elevated = groups.output.includes('S-1-16-12288') || groups.output.includes('S-1-16-16384');
  ctx.log(`the harness runs ${elevated ? 'elevated (high integrity)' : 'not elevated'}`);

  const cases: { name: string; expected: string; observed: string; ok: boolean }[] = [];
  let installKind = '';
  const casesFile = join(ctx.out, 'cases.json');
  const save = () => {
    writeFileSync(casesFile, JSON.stringify({ versionA, versionB, installKind, cases }, null, 2));
  };
  const record = (name: string, expected: string, observed: string, ok: boolean) => {
    cases.push({ name, expected, observed, ok });
    save();
    ctx.log(`${ok ? 'ok  ' : 'FAIL'} ${name}: ${observed}`);
    expect(ok, `${name}: expected ${expected}; observed ${observed}`);
  };
  /**
   * What the installed shell looked like when its case ended (taken by `quit` before it asks the shell to quit): printed
   * when the case fails, so that a runner run says where it stopped.
   */
  let snapshot: string[] = [];
  /** Runs one case; a wait that times out or a step that throws is recorded as the case's failure. */
  const attempt = async (
    name: string,
    expected: string,
    body: () => Promise<{ observed: string; ok: boolean }>,
  ) => {
    snapshot = [];
    let outcome: { observed: string; ok: boolean };
    try {
      outcome = await body();
    } catch (error) {
      outcome = { observed: error instanceof Error ? error.message : String(error), ok: false };
    }
    if (!outcome.ok) {
      for (const line of snapshot.length > 0
        ? snapshot
        : ['no installed shell was started by this case'])
        ctx.log(`${name}: diagnosis: ${line}`);
    }
    record(name, expected, outcome.observed, outcome.ok);
  };

  /**
   * `yanki updates sign` with the run's key held by Windows: the envelope file it writes, and the envelope as the
   * node's route serves it (the same without `publicKey`).
   */
  let signedFiles = 0;
  const signed = async (sequence: number, version: string, packagePath: string) => {
    signedFiles += 1;
    const file = join(ctx.out, `envelope-${String(signedFiles)}-sequence-${String(sequence)}.json`);
    const r = await rig.cli([
      'updates',
      'sign',
      '--thumbprint',
      thumbprint,
      '--sequence',
      String(sequence),
      '--version',
      version,
      '--package',
      packagePath,
      '--out',
      file,
    ]);
    expect(r.code === 0, `yanki updates sign (sequence ${String(sequence)}) failed:\n${r.output}`);
    const written = JSON.parse(readFileSync(file, 'utf8')) as Record<string, unknown>;
    expect(
      written.keyId === trustedKeyId && written.publicKey === trustedSpki,
      `yanki updates sign used another key (${String(written.keyId)}, expected ${trustedKeyId})`,
    );
    const served = Buffer.from(
      JSON.stringify({
        format: written.format,
        keyId: written.keyId,
        manifest: written.manifest,
        signature: written.signature,
      }),
    );
    return { file, served };
  };

  // The rehearsal before this round leaves the user's data folder on purpose (docs/operations.md 17.6): start clean.
  const local = join(env.LOCALAPPDATA ?? '', 'Yanki', 'Desktop');
  // Its WebView2 processes may still be letting go of the profile for a moment.
  rmSync(local, { recursive: true, force: true, maxRetries: 20, retryDelay: 500 });
  const logFile = join(local, 'logs', 'shell.jsonl');
  expect(
    (await command('reg', ['query', 'HKCU\\Software\\Yanki\\Desktop'])).code !== 0,
    'an earlier installation is still registered (HKCU\\Software\\Yanki\\Desktop)',
  );

  const msiexec = async (args: readonly string[], name: string) =>
    (
      await command(join(env.SystemRoot ?? 'C:\\Windows', 'System32', 'msiexec.exe'), [
        ...args,
        '/l*v',
        join(ctx.out, `msiexec-${name}.log`),
      ])
    ).code;
  const installedA = await msiexec(
    ['/i', msiA, '/qn', '/norestart', `SERVER_URL=${rig.front.origin}/`],
    'install-a',
  );
  const installDir =
    installedA === 0 ? await regValue('HKCU\\Software\\Yanki\\Desktop', 'InstallDir') : '';
  const exe = join(installDir, 'yanki-desktop.exe');
  const runningA = installedA === 0 ? await fileVersion(exe) : '';
  record(
    'installed',
    `msiexec 0, version ${versionA} installed for this user`,
    `msiexec ${String(installedA)}, ${runningA === '' ? 'nothing installed' : `version ${runningA} installed for this user`}`,
    installedA === 0 && runningA === versionA,
  );

  /**
   * The installed product build, started as start at sign-in starts it (or, with `how`, another installed copy and
   * other switches: the machine case starts the per-machine copy as a person does, without a switch); its entries in
   * the shell's own log. It is given no `WEBVIEW2_*` variable, so that a variable cannot stand in the policy's way
   * (`debugPortPolicy`).
   */
  let current: { pid: number | undefined; exitCode: () => number | null } | undefined;
  const start = (
    name: string,
    how: { exe: string; args: string[] } = { exe, args: ['--background'] },
  ) => {
    ctx.log(`${name}: starting the installed shell`);
    const startedAt = Date.now();
    const childEnv: NodeJS.ProcessEnv = {};
    for (const [k, v] of Object.entries(env))
      if (!k.toUpperCase().startsWith('WEBVIEW2_')) childEnv[k] = v;
    const child = spawn(how.exe, how.args, {
      stdio: 'ignore',
      windowsHide: true,
      env: childEnv,
    });
    let exited: number | null = null;
    child.on('exit', (code) => {
      exited = code ?? -1;
    });
    current = { pid: child.pid, exitCode: () => exited };
    const entries = () => readLog(logFile).filter((e) => e.t >= startedAt - 5);
    const waitFor = async (kind: string, predicate: (e: Entry) => boolean, timeoutMs: number) => {
      let hit: Entry | undefined;
      await waitUntil(
        `${name}: ${kind}`,
        () => {
          hit = entries().find((e) => e.kind === kind && predicate(e));
          return hit !== undefined;
        },
        timeoutMs,
      );
      if (hit === undefined) throw new Error('unreachable');
      return hit;
    };
    return { startedAt, entries, waitFor, exitCode: () => exited };
  };
  type Product = ReturnType<typeof start>;
  // A look ends 20 s to 3 min after the start, then the download and the checks: eight minutes is generous.
  const lookTimeout = 8 * 60_000;
  const endOfLook = async (p: Product) => {
    const ends = new Set([
      'update.refused',
      'update.current',
      'update.handed-over',
      'update.not-installing',
      'update.store-failed',
      'update.offer-changed',
      'update.off',
    ]);
    let hit: Entry | undefined;
    await waitUntil(
      'the look ended',
      () => {
        hit = p.entries().find((e) => ends.has(e.kind));
        return hit !== undefined;
      },
      lookTimeout,
    );
    if (hit === undefined) throw new Error('unreachable');
    return hit;
  };
  /**
   * WebView2's DevTools endpoint (127.0.0.1) for the starts inside `body`, through the vendor's machine policy
   * `HKLM\SOFTWARE\Policies\Microsoft\Edge\WebView2\AdditionalBrowserArguments`, value named after the
   * executable: documented to be appended to the arguments the shell passes. The product build has no switch of its
   * own for it. The first real run (2026-12-08) set `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` instead and waited 90 s on
   * a closed port. The documented and probable cause is elevation: the runner's account runs elevated, and an
   * elevated host ignores environment and HKCU overrides while honouring HKLM policy (Microsoft, "Develop secure
   * WebView2 apps", elevated host apps). It is not the whole explanation: on a developer machine the variable did not
   * open the port in a non-elevated host either, while the same switch passed through the API did, and that refusal
   * is unexplained. The policy route opened the port on its first runner run (2026-12-08, `81dd42b`: `signedin`
   * passed); it is not run on the developer machine (writing HKLM is not allowed there). The diagnosis below prints the
   * WebView2 command lines, which show whether `--remote-debugging-port` reached the browser process.
   * The value is removed when `body` ends, before anything else is started.
   */
  const debugPortPolicy = async <T>(port: number, body: () => Promise<T>): Promise<T> => {
    const key = 'HKLM\\SOFTWARE\\Policies\\Microsoft\\Edge\\WebView2\\AdditionalBrowserArguments';
    const keyExisted = (await command('reg', ['query', key])).code === 0;
    expect(
      !keyExisted || (await command('reg', ['query', key, '/v', 'yanki-desktop.exe'])).code !== 0,
      `${key} already names yanki-desktop.exe`,
    );
    const set = await command('reg', [
      'add',
      key,
      '/v',
      'yanki-desktop.exe',
      '/t',
      'REG_SZ',
      '/d',
      `--remote-debugging-port=${String(port)}`,
      '/f',
    ]);
    expect(set.code === 0, `could not set ${key}: ${set.output.trim()}`);
    try {
      return await body();
    } finally {
      await command(
        'reg',
        keyExisted ? ['delete', key, '/v', 'yanki-desktop.exe', '/f'] : ['delete', key, '/f'],
      );
    }
  };
  /** The installed shell's state for the diagnosis: its process, its log's last lines, its WebView2 processes. */
  const takeSnapshot = async () => {
    const lines: string[] = [];
    const c = current;
    const code = c?.exitCode() ?? null;
    lines.push(
      c === undefined
        ? 'no installed shell was started by this case'
        : code === null
          ? `the shell process started by this case is alive (pid ${String(c.pid)})`
          : `the shell process started by this case exited with code ${String(code)}`,
    );
    const ps = await command('powershell.exe', [
      '-NoProfile',
      '-NonInteractive',
      '-Command',
      "@(Get-CimInstance Win32_Process -Filter \"Name='yanki-desktop.exe' OR Name='msedgewebview2.exe'\" | Select-Object ProcessId,ParentProcessId,Name,CommandLine) | ConvertTo-Json -Compress",
    ]);
    let processes: {
      ProcessId: number;
      ParentProcessId: number;
      Name: string;
      CommandLine: string | null;
    }[] = [];
    try {
      const parsed = JSON.parse(ps.stdout.trim() || '[]') as unknown;
      processes = (Array.isArray(parsed) ? parsed : [parsed]) as typeof processes;
    } catch {
      lines.push(`the process list could not be read (exit ${String(ps.code)})`);
    }
    const profile = join(local, 'WebView2').toLowerCase();
    const shells = processes.filter((p) => p.Name.toLowerCase() === 'yanki-desktop.exe');
    const ours = processes.filter(
      (p) =>
        p.Name.toLowerCase() === 'msedgewebview2.exe' &&
        (p.CommandLine ?? '').toLowerCase().includes(profile),
    );
    const others = processes.filter(
      (p) => p.Name.toLowerCase() === 'msedgewebview2.exe' && !ours.includes(p),
    );
    lines.push(`yanki-desktop.exe processes: ${String(shells.length)}`);
    for (const p of shells)
      lines.push(
        `  pid ${String(p.ProcessId)} (parent ${String(p.ParentProcessId)}): ${redact(p.CommandLine)}`,
      );
    lines.push(
      `WebView2 processes on the shell's profile: ${String(ours.length)}; other WebView2 processes: ${String(others.length)}`,
    );
    for (const p of ours)
      lines.push(
        `  pid ${String(p.ProcessId)} (parent ${String(p.ParentProcessId)}): ${redact(p.CommandLine)}`,
      );
    const policy = await command('reg', [
      'query',
      'HKLM\\SOFTWARE\\Policies\\Microsoft\\Edge\\WebView2\\AdditionalBrowserArguments',
    ]);
    lines.push(
      `WebView2 machine policy AdditionalBrowserArguments: ${policy.code === 0 ? policy.output.trim().replace(/\s+/g, ' ') : 'not set'}`,
    );
    const log = existsSync(logFile)
      ? readFileSync(logFile, 'utf8')
          .split(/\r?\n/)
          .filter((l) => l.trim() !== '')
      : [];
    lines.push(
      `the shell's log (${logFile}): ${String(log.length)} lines, the last ${String(Math.min(40, log.length))}:`,
    );
    for (const l of log.slice(-40)) lines.push(`  ${l}`);
    snapshot = lines;
  };
  /** Asks every running copy to quit (the single-instance channel), then waits for it and its WebView2 processes. */
  const quit = async (installed = exe) => {
    // The diagnosis must never keep the shell from being asked to quit: a copy left running would make the next
    // case's start reach it over the single-instance channel, and its failure would hide where the run stopped.
    try {
      await takeSnapshot();
    } catch (error) {
      snapshot = [
        `the diagnosis could not be taken: ${error instanceof Error ? error.message : String(error)}`,
      ];
    }
    current = undefined;
    await command(installed, ['--quit'], 30_000);
    await waitUntil('the shell exited', async () => (await desktopProcesses()) === 0, 60_000);
    const profile = join(local, 'WebView2');
    await waitUntil(
      'its WebView2 processes exited',
      async () => (await profileProcesses(profile)) === 0,
      60_000,
    );
  };
  const handedOver = (p: Product) => p.entries().some((e) => e.kind === 'update.handed-over');
  /**
   * How a run ended after `from` (a hand-over, an installation started by the round), from its lines up to the first
   * start of another process (the log is one file for every start; the harness starts nothing meanwhile, so that start
   * is the installer's). Ended by the installer means the orderly way out: Windows's `session-end` (a query alone, or a
   * called-off end, is not an end), the page's moment (`presence.session-grace`, written before the end is passed on),
   * then the shell's own `process.exit`, and the process ending with code 0. A shell Restart Manager had to force (it
   * hung or failed after the query) has none of the last three.
   */
  const endOf = (p: Product, from: number) => {
    const all = p.entries();
    // The time bound alone tells the next start from this run's own (which precedes `from`); a pid is not compared,
    // Windows may give the next process the pid this one just freed.
    const next = all.find((e) => e.kind === 'process.start' && e.t >= from);
    const lines = all.filter((e) => e.t >= from && (next === undefined || e.t < next.t));
    const ownWatch = lines.find((e) => e.kind === 'update.installer-running');
    const sessionEnds = lines.filter((e) => e.kind === 'presence.session-end' && e.test === false);
    const endWord = sessionEnds.find((e) => e.what === 'session-end');
    const grace =
      endWord === undefined
        ? undefined
        : lines.find(
            (e) => e.kind === 'presence.session-grace' && e.test === false && e.t >= endWord.t,
          );
    const exitLine = lines.find(
      (e) => e.kind === 'process.exit' || e.kind === 'process.exit-forced',
    );
    const exitAfterEnd =
      grace === undefined
        ? undefined
        : lines.find((e) => e.kind === 'process.exit' && e.t >= grace.t);
    const byInstaller = exitAfterEnd !== undefined && p.exitCode() === 0;
    const closeApp = sessionEnds.some((e) => e.closeApp === true);
    const registered = lines.find((e) => e.kind === 'restart.registered');
    const notRegistered = lines.find((e) => e.kind === 'restart.not-registered');
    const ms = (e: Entry) => String(Math.round(e.t - from));
    const how =
      ownWatch !== undefined
        ? `its own watch (installer under way at ${text(ownWatch.ms)} ms, then it quit)`
        : byInstaller && grace !== undefined
          ? `ended by the installer (${sessionEnds.map((e) => text(e.what)).join(', ')} from ${ms(sessionEnds[0] ?? grace)} ms, close request of an installation: ${closeApp ? 'yes' : 'no'}; the page's moment ${text(grace.waitedMs)} ms; then process.exit)`
          : undefined;
    const notEnded =
      sessionEnds[0] === undefined
        ? 'neither by its own watch nor by the installer'
        : `not in order: Windows's ${sessionEnds.map((e) => text(e.what)).join(', ')} from ${ms(sessionEnds[0])} ms, but no session-end, page's moment and process.exit in that order with exit code 0`;
    const exit = `${exitLine === undefined ? 'no exit line' : `${exitLine.kind} ${ms(exitLine)} ms after`}, process exit code ${String(p.exitCode())}`;
    const restart =
      registered !== undefined
        ? `registered for Restart Manager's restart (${registered.ok === true ? 'ok' : 'failed'}${registered.background === true ? ', tray' : ''})`
        : notRegistered !== undefined
          ? `not registered for a restart (${text(notRegistered.reason)})`
          : 'no restart registration line';
    return {
      next,
      lines,
      ownWatch,
      byInstaller,
      grace,
      closeApp,
      registered,
      notRegistered,
      text: `${how ?? notEnded} (${exit}); ${restart}`,
      ok: how !== undefined,
    };
  };
  const text = (v: unknown) => (typeof v === 'string' ? v : JSON.stringify(v));
  const describe = (e: Entry) =>
    `${e.kind}${e.step === undefined ? '' : ` at ${text(e.step)}`}${e.reason === undefined ? '' : `: ${text(e.reason)}`}`;
  const served = (manifestBody: Buffer, packageBody?: Buffer) => {
    rig.front.intercept = (path) => {
      if (path === MANIFEST) return json(manifestBody);
      if (packageBody !== undefined && path === `${PACKAGE_PREFIX}${versionB}`)
        return { status: 200, body: packageBody, type: 'application/octet-stream' };
      return undefined;
    };
  };

  // The session as the front sees it: the application's own question (`GET /api/v1/auth/session`) with the signed-in
  // user's cookie, answered 200; and the sign-in page's or a sign-in's requests (every other `/api/v1/auth/` path: the
  // sign-in page lists the OIDC sources, a sign-in posts to its method's path).
  const SESSION_PATH = '/api/v1/auth/session';
  const sessionAnswered = (from: number, to = Number.POSITIVE_INFINITY) =>
    rig.front.requests.find(
      (r) =>
        r.at >= from &&
        r.at <= to &&
        r.method === 'GET' &&
        r.path === SESSION_PATH &&
        r.session === session &&
        r.status === 200,
    );
  const signInRequests = (from: number) =>
    rig.front.requests.filter(
      (r) => r.at >= from && r.path.startsWith('/api/v1/auth/') && r.path !== SESSION_PATH,
    );
  // The run's marker in the origin's storage: an IndexedDB database of its own (the application deletes only its own
  // `yanki-chat-` databases) and a localStorage key.
  const MARKER_DB = 'yanki-ci-update-marker';
  const MARKER_KEY = 'yanki.ci.updateMarker';
  const marker = randomBytes(16).toString('hex');
  /** What the page's origin holds: the database names, the marker in both places, and the session's user id. */
  const origin = (page: Page) =>
    page.evaluate(
      async ([db, key]) => {
        const names = (await indexedDB.databases()).flatMap((d) =>
          d.name === undefined ? [] : [d.name],
        );
        const fromDb = names.includes(db)
          ? await new Promise<string | null>((ok) => {
              const open = indexedDB.open(db);
              open.onerror = () => {
                ok(null);
              };
              open.onsuccess = () => {
                const conn = open.result;
                try {
                  const get = conn.transaction('m', 'readonly').objectStore('m').get('run');
                  get.onsuccess = () => {
                    conn.close();
                    ok(typeof get.result === 'string' ? get.result : null);
                  };
                  get.onerror = () => {
                    conn.close();
                    ok(null);
                  };
                } catch {
                  conn.close();
                  ok(null);
                }
              };
            })
          : null;
        const r = await fetch('/api/v1/auth/session', { credentials: 'same-origin' });
        const body = r.ok ? ((await r.json()) as { userId?: unknown; sessionId?: unknown }) : {};
        return {
          names,
          fromDb,
          fromStorage: localStorage.getItem(key),
          status: r.status,
          userId: typeof body.userId === 'string' ? body.userId : null,
          sessionId: typeof body.sessionId === 'string' ? body.sessionId : null,
        };
      },
      [MARKER_DB, MARKER_KEY] as const,
    );
  const writeMarker = (page: Page) =>
    page.evaluate(
      async ([db, key, value]) => {
        localStorage.setItem(key, value);
        await new Promise<void>((ok, fail) => {
          const open = indexedDB.open(db, 1);
          open.onupgradeneeded = () => {
            open.result.createObjectStore('m');
          };
          open.onerror = () => {
            fail(new Error('marker database'));
          };
          open.onsuccess = () => {
            const conn = open.result;
            const tx = conn.transaction('m', 'readwrite');
            tx.objectStore('m').put(value, 'run');
            tx.oncomplete = () => {
              conn.close();
              ok();
            };
            tx.onerror = () => {
              fail(new Error('marker write'));
            };
          };
        });
      },
      [MARKER_DB, MARKER_KEY, marker] as const,
    );
  const appDatabases = (names: readonly string[]) =>
    names.filter((n) => n.startsWith('yanki-chat-')).sort();

  // 1. Signed in inside the installed shell, as the shell's scenarios sign a user in (the session cookie).
  let before: { userId: string | null; sessionId: string | null; databases: string[] } = {
    userId: null,
    sessionId: null,
    databases: [],
  };
  let signedInAt = Date.now();
  await attempt(
    'signedin',
    `seeded user ${String(user)} signed in inside the installed shell: the application answered as that user and opened its local database`,
    async () => {
      const port = await freePort();
      return debugPortPolicy(port, async () => {
        const p = start('signedin');
        try {
          const { browser, context, page } = await attach(port, rig.front.origin, 90_000);
          try {
            await context.addCookies([
              {
                name: SESSION_COOKIE,
                value: rig.token(user),
                domain: '127.0.0.1',
                path: '/',
                httpOnly: true,
                secure: true,
                sameSite: 'Lax',
                expires: Math.floor(Date.now() / 1000) + (SESSION_HOURS - 1) * 3600,
              },
            ]);
            const cookieSetAt = Date.now();
            await page.reload();
            await waitUntil(
              'the application asked for its session with the cookie',
              () => sessionAnswered(cookieSetAt) !== undefined,
              60_000,
            );
            // From here on the application is signed in: a request of the sign-in page or a sign-in is a new sign-in.
            signedInAt = sessionAnswered(cookieSetAt)?.at ?? cookieSetAt;
            let seen = await origin(page);
            await waitUntil(
              "the application's local database",
              async () => {
                seen = await origin(page);
                return appDatabases(seen.names).length > 0;
              },
              90_000,
            );
            await writeMarker(page);
            const written = await origin(page);
            before = {
              userId: seen.userId,
              sessionId: seen.sessionId,
              databases: appDatabases(seen.names),
            };
            return {
              observed: `session answered ${String(seen.status)} as a user: ${seen.userId === null ? 'no' : 'yes'}; application databases ${String(before.databases.length)}; marker written: ${written.fromDb === marker && written.fromStorage === marker ? 'yes' : 'no'}; window process exit: ${p.exitCode() === null ? 'running' : String(p.exitCode())}`,
              ok:
                seen.status === 200 &&
                seen.userId !== null &&
                before.databases.length > 0 &&
                written.fromDb === marker &&
                written.fromStorage === marker,
            };
          } finally {
            await browser.close();
          }
        } finally {
          await quit();
        }
      });
    },
  );

  /** One look of the installed shell against what the front serves, ended by a refusal; nothing is handed over. */
  const refusal = (name: string, expected: string, step: string, reason: string) =>
    attempt(name, expected, async () => {
      const p = start(name);
      try {
        const begin = await p.waitFor('update.start', () => true, 60_000);
        installKind = text(begin.installKind);
        save();
        const end = await endOfLook(p);
        return {
          observed: `${describe(end)}; installation kind ${installKind}; the build trusts ${String(begin.keys)} key(s) and pins ${String(begin.signers)} signer(s); handed over: ${handedOver(p) ? 'yes' : 'no'}`,
          ok:
            begin.installKind === 'user' &&
            begin.keys === 1 &&
            begin.signers === 1 &&
            end.kind === 'update.refused' &&
            end.step === step &&
            end.reason === reason &&
            !handedOver(p),
        };
      } finally {
        await quit();
      }
    });

  // 2. The bytes that arrive are not the signed ones (one byte changed, same length). The manifest names A's package
  // bytes (not B's), so that the refusal it leaves behind (the same hash is not downloaded again for a day) does not
  // touch B.
  const changed = Buffer.from(bytesA);
  changed[4096] = (changed[4096] ?? 0) ^ 1;
  served((await signed(1, versionB, msiA)).served, changed);
  await refusal(
    'changedpackage',
    'refused at package: sha256; nothing handed over',
    'package',
    'sha256',
  );

  // 3. Signed by a key the build does not trust.
  served(envelope(stranger, manifest(2, releaseB)).served, bytesB);
  await refusal('unknownkey', 'refused at manifest: unknown key', 'manifest', 'unknown key');

  // 4. Signed by another certificate under the same trusted root: the chain is good, the signer is not the pinned one.
  served((await signed(2, versionB, msiOther)).served, bytesOther);
  await refusal(
    'othersigner',
    'refused at package: signer (Authenticode valid, signer not pinned)',
    'package',
    'signer',
  );
  rig.front.intercept = null;

  // 5. B on the node, as an operator publishes it (docs/operations.md 15.2): signed where the key is, then published.
  let published = { code: -1, output: '' };
  await attempt(
    'published',
    'yanki updates sign (the key Windows holds) and yanki updates publish exit 0',
    async () => {
      const envelopeB = await signed(3, versionB, msiB);
      published = await rig.cli(
        ['updates', 'publish', '--envelope', envelopeB.file, '--package', msiB],
        [`Yanki:Updates:TrustedKeyIds:0=${trustedKeyId}`],
      );
      return {
        observed: `sign exit 0 with the run's key (not exportable, found by thumbprint); publish exit ${String(published.code)}`,
        ok: published.code === 0,
      };
    },
  );

  // 6. The installer refuses at once (Windows Installer disabled by machine policy): the five-second watch sees the
  // real code and the application stays open.
  const policyKey = 'HKLM\\Software\\Policies\\Microsoft\\Windows\\Installer';
  const policySet = await command('reg', [
    'add',
    policyKey,
    '/v',
    'DisableMSI',
    '/t',
    'REG_DWORD',
    '/d',
    '2',
    '/f',
  ]);
  expect(policySet.code === 0, 'could not set the DisableMSI policy');
  try {
    await attempt(
      'installrefused',
      'handed over; the installer refuses within the 5 s watch (Windows Installer disabled by policy); the application stays open, state failed',
      async () => {
        const p = start('installrefused');
        try {
          const end = await endOfLook(p);
          const refused =
            end.kind === 'update.handed-over'
              ? await p.waitFor('update.install-refused', () => true, 60_000).catch(() => undefined)
              : undefined;
          const running = p.entries().find((e) => e.kind === 'update.installer-running');
          // The shell writes the refusal first and its state after it: wait for the state, do not read it once.
          const failed =
            refused !== undefined &&
            (await p
              .waitFor('update.state', (e) => e.state === 'failed' && e.t >= refused.t, 10_000)
              .then(
                () => true,
                () => false,
              ));
          const observed =
            refused !== undefined
              ? `installer ended with ${String(refused.code)} after ${String(refused.ms)} ms; application open: ${p.exitCode() === null ? 'yes' : 'no'}; state failed: ${failed ? 'yes' : 'no'}`
              : running !== undefined
                ? `the installer was still running after ${String(running.ms)} ms (code ${String(running.code)}); the shell quit`
                : describe(end);
          return { observed, ok: refused !== undefined && p.exitCode() === null && failed };
        } finally {
          await quit();
        }
      },
    );
  } finally {
    await command('reg', ['delete', policyKey, '/v', 'DisableMSI', '/f']);
  }
  // Forget the attempt, so that the next case starts as a copy that never failed (the rule "not again for that
  // version without the user" would otherwise hold B back).
  rmSync(join(local, 'update-state.json'), { force: true });
  rmSync(join(local, 'updates'), { recursive: true, force: true });

  // 6b. The installation fails after Restart Manager closed A (a throw-away package of this run: B with one action
  // that fails just before InstallFinalize, re-signed by the run's signer; the real B is not touched). The package's
  // fatal-error action starts the installed version, which is A again: in the tray as it was, the failure shown, the
  // tray offering one more try, nothing handed over again on its own, exactly one instance.
  await attempt(
    'failingpackage',
    `B copied, one action that fails between InstallFiles and InstallFinalize, a package code of its own; read back after the change script's process ended: as reported, nothing else changed; the copy closed (exclusive access); signed again by the run's signer`,
    async () => {
      const made = await failingPackage(msiB, join(ctx.out, 'failing'));
      served((await signed(3, versionB, made.copy)).served, readFileSync(made.copy));
      const late = made.failLate > made.installFiles && made.failLate < made.installFinalize;
      const ownCode = made.packageCode !== '' && made.packageCode !== made.packageCodeOfB;
      return {
        observed: `YankiCiFailLate at ${String(made.failLate)} (InstallFiles ${String(made.installFiles)}, InstallFinalize ${String(made.installFinalize)}); package code ${ownCode ? 'its own' : 'NOT its own'}; read back: ${made.differences.length === 0 ? 'as reported, one row more in CustomAction and InstallExecuteSequence, every other table as in B' : made.differences.join('; ')}; exclusive access at attempt ${String(made.exclusive.attempts)} after ${String(made.exclusive.ms)} ms${made.exclusive.attempts > 1 ? ` (held by something outside the round first: ${made.exclusive.error})` : ''}; signed (exit 0) and its envelope signed with the run's key`,
        ok: late && ownCode && made.differences.length === 0,
      };
    },
  );
  await attempt(
    'installfailed',
    `a package that fails after A was closed: ${versionA} running again (started by the package's fatal-error action with --after-update, in the tray), the failure shown, one more try offered, nothing handed over again, one instance`,
    async () => {
      const p = start('installfailed');
      try {
        const handed = await p.waitFor('update.handed-over', () => true, lookTimeout);
        await waitUntil('version A ended after the hand-over', () => p.exitCode() !== null, 60_000);
        const back = await p.waitFor('process.start', (e) => e.t >= handed.t, 3 * 60_000);
        const begin = await p.waitFor(
          'update.start',
          (e) => e.t >= back.t && e.afterUpdate === true,
          60_000,
        );
        const failedState = await p
          .waitFor('update.state', (e) => e.t >= back.t && e.state === 'failed', 60_000)
          .catch(() => undefined);
        const offered = await p
          .waitFor(
            'tray.menu',
            (e) => e.t >= back.t && Array.isArray(e.items) && e.items.includes('update-retry'),
            60_000,
          )
          .catch(() => undefined);
        // Its first look (20 s to 3 min after its start) finds the same package and does not hand it over again.
        const look = await p
          .waitFor(
            'update.not-installing',
            (e) => e.t >= back.t && e.reason === 'earlier attempts failed',
            lookTimeout,
          )
          .catch(() => undefined);
        const again = p.entries().some((e) => e.kind === 'update.handed-over' && e.t > handed.t);
        const endA = endOf(p, handed.t);
        const instances = await desktopProcesses();
        const installed = await fileVersion(exe);
        const record = await installerRecord(p.startedAt);
        const failedInOurs = record.failedActions.includes('YankiCiFailLate');
        return {
          observed: [
            `version A ended: ${endA.text}`,
            `Windows Installer's record: failed actions ${record.failedActions.length === 0 ? 'none' : record.failedActions.join(', ')}, installation status ${record.statuses.length === 0 ? 'none' : record.statuses.map(String).join(', ')}`,
            `started again ${String(Math.round(back.t - handed.t))} ms after the hand-over: version ${text(back.version)}, --after-update: yes, in the tray: ${begin.background === true ? 'yes' : 'no'}, last attempt ${text(begin.last)}`,
            `state failed: ${failedState === undefined ? 'no' : 'yes'}; one more try offered: ${offered === undefined ? 'no' : 'yes'}`,
            `its look: ${look === undefined ? 'did not end with "earlier attempts failed"' : 'not handed over again (earlier attempts failed)'}; handed over again: ${again ? 'yes' : 'no'}`,
            `installed file version ${installed}; yanki-desktop.exe processes ${String(instances)}`,
          ].join('; '),
          ok:
            endA.ok &&
            endA.registered === undefined &&
            failedInOurs &&
            back.version === versionA &&
            begin.background === true &&
            begin.last === 'Failed' &&
            failedState !== undefined &&
            offered !== undefined &&
            look !== undefined &&
            !again &&
            installed === versionA &&
            instances === 1,
        };
      } finally {
        await quit();
      }
    },
  );
  rig.front.intercept = null;
  rmSync(join(local, 'update-state.json'), { force: true });
  rmSync(join(local, 'updates'), { recursive: true, force: true });

  // 7. The update itself. 8. B's window keeps the session (checked while B, started by the installer, runs).
  let sessionAfter: { observed: string; ok: boolean } = {
    observed: 'not reached (the update did not complete)',
    ok: false,
  };
  await attempt(
    'positive',
    `${versionA} -> ${versionB}: A signed in; downloaded through WebView2 (route devtools), handed over while the shell held the package; A ended by the installer (Restart Manager) or by its own watch; ${versionB} installed and started by the installer with --after-update in the tray; the shell's data kept`,
    async () => {
      const pinBefore = readJson(join(local, 'state.json'))?.pin;
      const profileBefore = existsSync(join(local, 'WebView2'));
      const p = start('positive');
      try {
        const handed = await p.waitFor('update.handed-over', () => true, lookTimeout);
        const signedInA = sessionAnswered(p.startedAt, handed.t) !== undefined;
        // T5: WebView2's own network stack carries the package; WinHTTP is only the fallback after the first path
        // errors, so a fallback here fails the case and names that error.
        const download = p
          .entries()
          .find((e) => e.kind === 'update.package' && e.route !== undefined);
        const route = download?.route;
        const firstPathError = download?.firstPathError;
        // After the hand-over version A ends one of two ways, both right: Windows Installer's Restart Manager ends it
        // (the package asks for it, `MSIRMSHUTDOWN=1`; the shell leaves through its session-end handler, which gives the
        // page its moment), or its own watch sees the installer still under way after `WATCH_INSTALLER_MS`
        // (`update.installer-running`) and it quits. The process waited for is the one this case started, by its
        // handle: never another start's. The run handed the package over itself, so it must not register for Restart
        // Manager's restart (the package's start is the one way back: one instance).
        await waitUntil('version A ended after the hand-over', () => p.exitCode() !== null, 60_000);
        const endedAt = Date.now();
        const applied = await p.waitFor(
          'update.applied',
          (e) => e.version === versionB,
          10 * 60_000,
        );
        const all = p.entries();
        const endA = endOf(p, handed.t);
        const startB = endA.next;
        // Started by the installer: a process other than the one this case started, with `--after-update` (the
        // harness never gives that switch), after the hand-over.
        const restarted =
          startB === undefined
            ? undefined
            : all.find(
                (e) => e.kind === 'update.start' && e.t >= startB.t && e.afterUpdate === true,
              );
        const runningB = await fileVersion(exe);
        const pinAfter = readJson(join(local, 'state.json'))?.pin;
        const pinKept =
          pinAfter !== undefined && JSON.stringify(pinBefore) === JSON.stringify(pinAfter);
        const profileKept = profileBefore && existsSync(join(local, 'WebView2'));

        // B's window (hidden, in the tray) loads the application, which asks for its session with the cookie A had.
        const answered = await waitUntil(
          "B's application asked for its session",
          () => sessionAnswered(applied.t) !== undefined,
          90_000,
        ).then(
          () => true,
          () => false,
        );
        const signIns = signInRequests(signedInAt);
        const otherSessions = rig.front.requests.filter(
          (r) =>
            r.at >= applied.t &&
            r.path === SESSION_PATH &&
            // A request still in flight has no status yet: it is not an answer.
            (r.session !== session || (r.status !== undefined && r.status !== 200)),
        );
        // Exactly one instance once B settled: the package's start and nothing else (A did not register for a restart).
        await sleep(10_000);
        const instances = await desktopProcesses();
        sessionAfter = {
          observed: `B (${text(applied.version)}, started by the installer) asked for its session with the signed-in user's cookie: ${answered ? 'answered 200' : 'not within 90 s'}; other session answers after the update: ${String(otherSessions.length)}; requests of the sign-in page or a sign-in since the user was signed in: ${String(signIns.length)}`,
          ok: answered && otherSessions.length === 0 && signIns.length === 0,
        };
        return {
          observed: [
            `A signed in before the update: ${signedInA ? 'yes' : 'no'}`,
            `handed over ${text(handed.version)} (download route ${text(route)}${firstPathError === undefined || firstPathError === null ? '' : `, first path failed: ${text(firstPathError)}`})`,
            `version A ended: ${endA.text}, seen ${String(Math.round(endedAt - handed.t))} ms after the hand-over`,
            `the installer started ${startB === undefined ? 'no other process' : `pid ${text(startB.pid)} (version ${text(startB.version)}), ${String(Math.round(startB.t - handed.t))} ms after the hand-over`}`,
            `started with --after-update: ${restarted === undefined ? 'no' : 'yes'}, in the tray: ${restarted?.background === true ? 'yes' : 'no'}, installation kind ${text(restarted?.installKind)}`,
            `applied ${text(applied.version)}, installed file version ${runningB}`,
            `pinned origin kept: ${pinKept ? 'yes' : 'no'}`,
            `WebView2 profile kept: ${profileKept ? 'yes' : 'no'}`,
            `yanki-desktop.exe processes 10 s after: ${String(instances)}`,
          ].join('; '),
          ok:
            signedInA &&
            route === 'devtools' &&
            endA.ok &&
            endA.registered === undefined &&
            instances === 1 &&
            startB?.version === versionB &&
            restarted?.background === true &&
            restarted.installKind === 'user' &&
            runningB === versionB &&
            pinKept &&
            profileKept,
        };
      } finally {
        await quit();
      }
    },
  );
  await attempt(
    'sessionkept',
    `B's window is user ${String(user)}'s signed-in application without a new sign-in: the same session cookie, answered 200; no sign-in request`,
    () => Promise.resolve(sessionAfter),
  );

  // 9. The local data: B started once more, its origin read over the DevTools port.
  await attempt(
    'localdatakept',
    "B's origin still holds the run's marker (IndexedDB and localStorage) and the application's own database, and answers with the same user's same session",
    async () => {
      const port = await freePort();
      return debugPortPolicy(port, async () => {
        const p = start('localdatakept');
        try {
          const { browser, page } = await attach(port, rig.front.origin, 90_000);
          try {
            const seen = await origin(page);
            const databases = appDatabases(seen.names);
            const kept = before.databases.every((n) => databases.includes(n));
            return {
              observed: `marker in IndexedDB: ${seen.fromDb === marker ? 'yes' : 'no'}, in localStorage: ${seen.fromStorage === marker ? 'yes' : 'no'}; application databases before ${String(before.databases.length)}, now ${String(databases.length)}, all kept: ${kept ? 'yes' : 'no'}; session ${String(seen.status)}, same user: ${seen.userId !== null && seen.userId === before.userId ? 'yes' : 'no'}, same session: ${seen.sessionId !== null && seen.sessionId === before.sessionId ? 'yes' : 'no'}; version ${text(p.entries().find((e) => e.kind === 'process.start')?.version)}`,
              ok:
                seen.fromDb === marker &&
                seen.fromStorage === marker &&
                before.databases.length > 0 &&
                kept &&
                seen.status === 200 &&
                seen.userId !== null &&
                seen.userId === before.userId &&
                seen.sessionId !== null &&
                seen.sessionId === before.sessionId,
            };
          } finally {
            await browser.close();
          }
        } finally {
          await quit();
        }
      });
    },
  );

  // 10. An older version, validly signed and offered as the newest (a higher sequence): refused under its own reason
  // (not "up to date"), with the two versions; nothing is downloaded.
  served((await signed(4, versionA, msiA)).served);
  const since = Date.now();
  await attempt(
    'olderversion',
    `${versionA} offered to ${versionB} as the newest: update.refused at manifest (older than the running version, offered ${versionA}, running ${versionB}), no package requested, nothing handed over`,
    async () => {
      const old = start('olderversion');
      try {
        const end = await endOfLook(old);
        const packages = rig.front.requests.filter(
          (r) => r.at >= since && r.path.startsWith(PACKAGE_PREFIX),
        );
        return {
          observed: `${describe(end)}${end.offered === undefined ? '' : ` (offered ${text(end.offered)}, running ${text(end.running)})`}; package requests ${String(packages.length)}; handed over: ${handedOver(old) ? 'yes' : 'no'}`,
          ok:
            end.kind === 'update.refused' &&
            end.step === 'manifest' &&
            end.reason === 'older than the running version' &&
            end.offered === versionA &&
            end.running === versionB &&
            packages.length === 0 &&
            !handedOver(old),
        };
      } finally {
        await quit();
      }
    },
  );
  rig.front.intercept = null;

  const removed = await msiexec(['/x', msiB, '/qn', '/norestart'], 'uninstall-b');
  record('uninstalled', 'msiexec /x exits 0', `exit ${String(removed)}`, removed === 0);

  // 11. A per-machine installation updated from outside while a person's Yanki runs, the way IT does it at the desk
  // or a person runs the package elevated: in the person's own session. (A deployment tool runs as SYSTEM in session
  // 0, where Restart Manager cannot close an application of another session (RmShutdown, "Remarks"): the runner has
  // one session and cannot stage that.) A is started as a person starts it (the window shown); the page hides itself
  // busy for a moment and writes a marker when it learns it is hidden, as the drafts' store does; A has run for more
  // than a minute (RegisterApplicationRestart: "only ... if it has been running for a minimum of 60 seconds"). Then B
  // is installed for the machine. Expected: A leaves through its session-end handler with the installer's close
  // request, registers for Restart Manager's restart and gives the page its moment; the marker is in the origin's
  // storage at the next start. Windows Installer then restarts the registered application ("Using Windows Installer
  // with Restart Manager": "Restart Manager restarts registered applications after the installation"), and the case
  // requires that restart: exactly one instance of B, the process the restart started (its own `process.start` line,
  // its pid, its command line with the restart's switch `--restarted`), judged as an installer's start
  // (`update.start` with `afterUpdate`), and back the way it was closed: A's window was shown, so the restart's window
  // is shown too, without asking for the foreground (its own `window.shown` line, cause `UpdaterRelaunch`, `activate`
  // false; docs/operations.md 17.5). No restart within `RESTART_WAIT_MS` after msiexec returned fails the case,
  // elevated or not, and so does a restart whose window is not shown within `SHOW_WAIT_MS` of its start.
  // The shell shows the window at its page's first paint (`webview::lifecycle`, `ui::first_paint_cause`), not at its
  // start, so the case waits for the line itself. `SHOW_WAIT_MS` is the limit the round already gives a freshly started
  // installed shell to have its page up (`attach(..., 90_000)` in every case that attaches, and 90 s for B's page to
  // ask for its session in `positive`), counted from the restart's `process.start`. The restarted instance needs for
  // that paint what A had: the address A's installation wrote for the machine, which B's installation keeps (the
  // package's `KeepServerUrlMachine`), the rig's front (up for the whole round, no interception since `olderversion`)
  // and the WebView2 runtime on the same profile. The block's debug-port policy is still set when it starts, with the
  // arguments A started with, so its WebView2 gets the same switch; the case never connects to the restarted instance
  // (the harness disconnected from A's page before msiexec) and asks it to quit only after the wait, so nothing of the
  // case keeps the page from painting. Only an installer's start writes cause `UpdaterRelaunch` (`--after-update`, or
  // `--restarted` without `--background`); A's lines precede its exit, and the marker step starts with
  // `--background` after the block, so the line is the restarted instance's. Microsoft's page says RmRestart restarts
  // no application that runs elevated (RmRestart, "Remarks"); the runner did otherwise: on 2026-12-08 (`bf741c46`)
  // the shell and the installation both ran elevated in the runner's one session and B came back, one instance, not
  // asking for the foreground (docs/operations.md 17.5; that run's text printed "no" also for no `window.shown` line,
  // so it did not show that the window was shown). That is one elevated run on the runner: a person's non-elevated
  // session is the laboratory's to look at, and a deployment as SYSTEM from session 0 is not staged here at all.
  // The restart is recognised from lines written after msiexec started (`from`): the harness starts nothing between
  // `from` and the count of processes, A's own lines all precede its exit, and a per-machine installation starts
  // nothing of its own (`LaunchAfterUpdate` and `LaunchAfterFailedUpdate` need RELAUNCH=1 and a per-user
  // installation), so the first `process.start` after `from` is the restart; the pid and the command line of the one
  // process that runs then confirm it. The green run's log printed no times for the order of msiexec's return and the
  // restart (Windows Installer restarts at the end of the installation, before or as msiexec returns): the case now
  // prints both, measured from `from`, and looks for the restart from `from` on, so a restart before msiexec returned
  // counts.
  // The marker step after it starts the installed shell again (`--background`): `quit(exeM)` has asked the restarted
  // instance to quit over the single-instance channel (five seconds after its `process.start`, its channel is up) and
  // waited until no yanki-desktop.exe and no WebView2 process of the profile is left, and Restart Manager restarts
  // once, so the marker start is the only instance and reads the profile itself. A restart later than the wait has
  // already failed the case; the marker step's own failure then does not replace the case's text.
  const RESTART_WAIT_MS = 60_000;
  const SHOW_WAIT_MS = 90_000;
  await attempt(
    'machineclose',
    `${versionA} per machine, the window shown, updated to ${versionB} for the machine from the person's session: A ended by the installer's close request in order, registered for a restart, the page's moment used (a marker the hidden page wrote after 150 ms of work is kept); restarted by Windows Installer within ${String(RESTART_WAIT_MS / 1000)} s after msiexec returned: exactly one instance of B, the restarted process (--restarted), an installer's start (--after-update), its window shown within ${String(SHOW_WAIT_MS / 1000)} s of its start without asking for the foreground (window.shown, UpdaterRelaunch)`,
    async () => {
      const installedM = await msiexec(
        ['/i', msiA, '/qn', '/norestart', 'ALLUSERS=1', `SERVER_URL=${rig.front.origin}/`],
        'install-a-machine',
      );
      expect(
        installedM === 0,
        `the per-machine installation of A ended with ${String(installedM)}`,
      );
      const exeM = join(
        await regValue('HKLM\\SOFTWARE\\Yanki\\Desktop', 'InstallDir'),
        'yanki-desktop.exe',
      );
      const GRACE_DB = 'yanki-ci-grace-marker';
      const GRACE_KEY = 'yanki.ci.graceMarker';
      try {
        const port = await freePort();
        const closed = await debugPortPolicy(port, async () => {
          const p = start('machineclose', { exe: exeM, args: [] });
          try {
            const { browser, page } = await attach(port, rig.front.origin, 90_000);
            try {
              await waitUntil(
                'the page is visible',
                async () => (await page.evaluate(() => document.visibilityState)) === 'visible',
                60_000,
              );
              await page.evaluate(
                ([db, key]) => {
                  document.addEventListener('visibilitychange', () => {
                    if (document.visibilityState !== 'hidden') return;
                    const end = performance.now() + 150;
                    while (performance.now() < end);
                    const at = Date.now();
                    localStorage.setItem(key, String(at));
                    const open = indexedDB.open(db, 1);
                    open.onupgradeneeded = () => {
                      open.result.createObjectStore('m');
                    };
                    open.onsuccess = () => {
                      const conn = open.result;
                      const tx = conn.transaction('m', 'readwrite');
                      tx.objectStore('m').put(at, 'hidden');
                      tx.oncomplete = () => {
                        conn.close();
                      };
                    };
                  });
                },
                [GRACE_DB, GRACE_KEY] as const,
              );
            } finally {
              await browser.close();
            }
            const ran = Date.now() - p.startedAt;
            if (ran < 70_000) await sleep(70_000 - ran);
            const from = Date.now();
            const code = await msiexec(
              ['/i', msiB, '/qn', '/norestart', 'ALLUSERS=1'],
              'update-machine',
            );
            const returned = Date.now();
            await waitUntil('A ended', () => p.exitCode() !== null, 60_000).catch(() => undefined);
            // Windows Installer restarts registered applications at the end of the installation: the first start
            // after `from` (also one before msiexec returned), waited for until RESTART_WAIT_MS after the return.
            const again = await p
              .waitFor(
                'process.start',
                (e) => e.t >= from,
                Math.max(0, returned + RESTART_WAIT_MS - Date.now()),
              )
              .catch(() => undefined);
            // The restarted instance shows its window at its page's first paint: its own `window.shown`, waited for
            // up to SHOW_WAIT_MS from its `process.start`, before the processes are read and before it is asked to quit.
            const shown =
              again === undefined
                ? undefined
                : await p
                    .waitFor(
                      'window.shown',
                      (e) => e.t >= again.t,
                      Math.max(0, again.t + SHOW_WAIT_MS - Date.now()),
                    )
                    .catch(() => undefined);
            // At least five seconds after the restart's start (or after the wait for one), so that a second instance
            // would be seen and the single-instance channel the quit uses is up.
            const settle = (again?.t ?? Date.now()) + 5_000 - Date.now();
            if (settle > 0) await sleep(settle);
            const running = await desktopCommandLines();
            const readAt = Date.now();
            const end = endOf(p, from);
            const after = (kind: string) =>
              again === undefined
                ? undefined
                : p.entries().find((e) => e.kind === kind && e.t >= again.t && e.t <= readAt);
            const begin = after('update.start');
            // What the log holds from the restart's start on (kinds and times), for a restart that showed no window.
            const logSinceRestart =
              again === undefined
                ? ''
                : p
                    .entries()
                    .filter((e) => e.t >= again.t && e.t <= readAt)
                    .slice(0, 40)
                    .map((e) => `${e.kind} ${String(Math.round(e.t - again.t))}`)
                    .join(', ');
            // What the log holds from msiexec's start on (kinds and times), for a case that saw no restart.
            const logSince = p
              .entries()
              .filter((e) => e.t >= from)
              .slice(0, 40)
              .map((e) => `${e.kind} ${String(Math.round(e.t - from))}`)
              .join(', ');
            return {
              code,
              from,
              end,
              again,
              begin,
              shown,
              running,
              logSince,
              logSinceRestart,
              returnedMs: returned - from,
              version: await fileVersion(exeM),
            };
          } finally {
            await quit(exeM);
          }
        });
        // The marker, read at the next start (B, for the machine). A failure here (a late restart met by this start,
        // an attach that times out) is reported beside the restart's verdict, not instead of it.
        const port2 = await freePort();
        const readMarker = () =>
          debugPortPolicy(port2, async () => {
            start('machineclose-marker', { exe: exeM, args: ['--background'] });
            try {
              const { browser, page } = await attach(port2, rig.front.origin, 90_000);
              try {
                return await page.evaluate(
                  async ([db, key]) => {
                    const fromStorage = localStorage.getItem(key);
                    const names = (await indexedDB.databases()).map((d) => d.name);
                    const fromDb = names.includes(db)
                      ? await new Promise<unknown>((ok) => {
                          const open = indexedDB.open(db);
                          open.onerror = () => {
                            ok(null);
                          };
                          open.onsuccess = () => {
                            const conn = open.result;
                            try {
                              const get = conn
                                .transaction('m', 'readonly')
                                .objectStore('m')
                                .get('hidden');
                              get.onsuccess = () => {
                                conn.close();
                                ok(get.result);
                              };
                              get.onerror = () => {
                                conn.close();
                                ok(null);
                              };
                            } catch {
                              conn.close();
                              ok(null);
                            }
                          };
                        })
                      : null;
                    return { fromStorage, fromDb: typeof fromDb === 'number' ? fromDb : null };
                  },
                  [GRACE_DB, GRACE_KEY] as const,
                );
              } finally {
                await browser.close();
              }
            } finally {
              await quit(exeM);
            }
          });
        let marker: { fromStorage: string | null; fromDb: number | null } = {
          fromStorage: null,
          fromDb: null,
        };
        let markerError: string | undefined;
        try {
          marker = await readMarker();
        } catch (error) {
          markerError = error instanceof Error ? error.message : String(error);
        }
        const {
          code,
          end,
          again,
          begin,
          shown,
          running,
          logSince,
          logSinceRestart,
          returnedMs,
          version,
        } = closed;
        // The restart is required (elevated or not): the one process that runs is the one whose start line came after
        // msiexec started, and it was started with the restart's own switch.
        const restarted = again === undefined ? undefined : running.list[0];
        const restartOk =
          again !== undefined &&
          running.known &&
          running.list.length === 1 &&
          restarted !== undefined &&
          restarted.pid === again.pid &&
          / --restarted(\s|$)/.test(restarted.commandLine) &&
          again.version === versionB &&
          begin?.afterUpdate === true &&
          shown?.cause === 'UpdaterRelaunch' &&
          shown.activate === false;
        const ms = (t: number) => String(Math.round(t));
        const processes = running.known
          ? undefined
          : `the process list could not be read (exit ${String(running.exit)})`;
        const restartText =
          again === undefined
            ? `no restart came within ${String(RESTART_WAIT_MS / 1000)} s after msiexec returned (msiexec returned ${ms(returnedMs)} ms after it started); ${processes ?? `yanki-desktop.exe processes ${String(running.list.length)}`}; the log from msiexec's start (kind, ms after it): ${logSince === '' ? 'nothing' : logSince}`
            : `${shown === undefined ? `restarted, but no window was shown within ${String(SHOW_WAIT_MS / 1000)} s; ` : ''}restarted ${ms(again.t - closed.from)} ms after msiexec started, ${ms(again.t - closed.from - returnedMs)} ms from its return (msiexec returned at ${ms(returnedMs)} ms): version ${text(again.version)}, pid ${text(again.pid)}; running ${processes ?? `${String(running.list.length)} (${running.list.map((r) => `pid ${String(r.pid)}${r.pid === again.pid ? ' (the restarted one)' : ''}: ${restartSwitches(r.commandLine)}`).join(', ')})`}; --after-update: ${begin?.afterUpdate === true ? 'yes' : 'no'}; ${shown === undefined ? `window shown: no line within ${String(SHOW_WAIT_MS / 1000)} s; the log since the restart (kind, ms after its start): ${logSinceRestart === '' ? 'nothing' : logSinceRestart}` : `window shown ${ms(shown.t - again.t)} ms after the restart's start, cause ${text(shown.cause)}, asking for the foreground: ${shown.activate === false ? 'no' : shown.activate === true ? 'yes' : text(shown.activate)}`}`;
        const markerKept = marker.fromDb !== null;
        // Kept is not enough: the page runs in WebView2's own processes, which outlive the shell, so the marker could
        // be stored with no moment at all. It must have been written (the page's clock and the log's are the same epoch
        // milliseconds) after Windows's first word of the end and no later than the end of the page's moment, which
        // the shell writes only after it waited, and so before the shell's own exit.
        const firstWord = end.lines.find(
          (e) => e.kind === 'presence.session-end' && e.test === false,
        );
        const exitLine = end.lines.find((e) => e.kind === 'process.exit');
        const inMoment =
          marker.fromDb !== null &&
          firstWord !== undefined &&
          end.grace !== undefined &&
          exitLine !== undefined &&
          marker.fromDb >= firstWord.t &&
          marker.fromDb <= end.grace.t &&
          marker.fromDb <= exitLine.t;
        return {
          observed: [
            `msiexec ${String(code)}, installed file version ${version}`,
            `A ended: ${end.text}`,
            restartText,
            `the hidden page's marker after 150 ms of work: ${markerError === undefined ? '' : `not read (${markerError}) `}IndexedDB ${markerKept ? `yes, written ${firstWord === undefined ? '(no session-end line)' : `${String(Math.round((marker.fromDb ?? 0) - firstWord.t))} ms after Windows's first word`} and ${end.grace === undefined ? '(no page moment line)' : `${String(Math.round((marker.fromDb ?? 0) - end.grace.t))} ms from the end of the page's moment`}; inside the moment: ${inMoment ? 'yes' : 'no'}` : 'no'}, localStorage ${marker.fromStorage === null ? 'no' : 'yes'}`,
          ].join('; '),
          ok:
            code === 0 &&
            version === versionB &&
            end.ok &&
            end.closeApp &&
            end.registered?.ok === true &&
            restartOk &&
            inMoment,
        };
      } finally {
        // B if the update went ahead, A if it did not (the other one answers that it is not installed).
        const removedB = await msiexec(['/x', msiB, '/qn', '/norestart'], 'uninstall-machine-b');
        const removedA = await msiexec(['/x', msiA, '/qn', '/norestart'], 'uninstall-machine-a');
        ctx.log(
          `machineclose: the per-machine copy removed (msiexec /x B ${String(removedB)}, /x A ${String(removedA)})`,
        );
      }
    },
  );
  return { versionA, versionB, installKind, cases };
}

/**
 * `makeFailingCopy`'s change script: copy, one deferred action that fails just before InstallFinalize, a package code
 * of its own, commit; then one JSON line with what it did. It does not sign: the copy stays open in this process until
 * the process ends. Windows Installer's automation objects each hold a handle on the database, and the database stays
 * open until the last of them is closed: the views (`View.Close` ends a view's execution, it does not close its
 * handle), the summary information and the database itself. A PowerShell object is closed only when .NET releases its
 * wrapper, which the garbage collector does when it chooses. The first runner run (2026-12-08) signed inside this
 * process with only the database released, and signtool found the copy in use; so did every local run of that order
 * (the copy opened for exclusive access where the signer started, three runs of three). The process boundary closes
 * them all for certain: Windows closes every handle of a process as it ends (ExitProcess), before the harness sees
 * the end.
 */
const FAILING_SCRIPT = String.raw`param([string] $Msi, [string] $Copy)
$ErrorActionPreference = 'Stop'
Copy-Item -LiteralPath $Msi -Destination $Copy -Force
function Invoke-Com($Object, [string] $Name, [string] $Kind, [object[]] $Arguments) {
    return $Object.GetType().InvokeMember($Name, $Kind, $null, $Object, $Arguments)
}
$installer = New-Object -ComObject WindowsInstaller.Installer
# 1: msiOpenDatabaseModeTransact. No name below is a reserved word of Windows Installer's SQL: no quotes needed.
$db = Invoke-Com $installer 'OpenDatabase' 'InvokeMethod' @($Copy, 1)
function Invoke-Sql([string] $Sql) {
    $view = Invoke-Com $db 'OpenView' 'InvokeMethod' @($Sql)
    Invoke-Com $view 'Execute' 'InvokeMethod' $null | Out-Null
    return $view
}
function Close-View($View) { Invoke-Com $View 'Close' 'InvokeMethod' $null | Out-Null }
function Get-Ints([string] $Sql) {
    $view = Invoke-Sql $Sql
    $out = @()
    while ($null -ne ($row = Invoke-Com $view 'Fetch' 'InvokeMethod' $null)) {
        $out += [int](Invoke-Com $row 'IntegerData' 'GetProperty' @(1))
    }
    Close-View $view
    return $out
}
$finalize = @(Get-Ints "SELECT Sequence FROM InstallExecuteSequence WHERE Action = 'InstallFinalize'")[0]
$before = @(Get-Ints 'SELECT Sequence FROM InstallExecuteSequence' | Where-Object { $_ -lt $finalize } | Sort-Object)[-1]
if ($finalize - $before -lt 2) { throw "no free sequence number before InstallFinalize ($before, $finalize)" }
$files = @(Get-Ints "SELECT Sequence FROM InstallExecuteSequence WHERE Action = 'InstallFiles'")[0]
$sequence = $finalize - 1
if ($sequence -le $files) { throw "the failing action would not come after InstallFiles ($files, $sequence)" }
# 1058 = 34 (an executable by its path, Source the working directory) + 1024 (deferred: it runs while the script is
# executed, after InstallFiles replaced A's files and RemoveExistingProducts removed A, so that only the rollback puts A
# back). Impersonated, return code checked: exit 1 fails the installation (1722, then 1603).
Close-View (Invoke-Sql "INSERT INTO CustomAction (Action, Type, Source, Target) VALUES ('YankiCiFailLate', 1058, 'TARGETDIR', '""[SystemFolder]cmd.exe"" /c exit 1')")
Close-View (Invoke-Sql "INSERT INTO InstallExecuteSequence (Action, Condition, Sequence) VALUES ('YankiCiFailLate', '', $sequence)")
# A package code of its own (summary information, PID_REVNUMBER): one code names one exact package, and the real B is
# installed on the same runner after this copy.
$summary = Invoke-Com $db 'SummaryInformation' 'GetProperty' @(20)
$packageCodeOfB = [string](Invoke-Com $summary 'Property' 'GetProperty' @(9))
$packageCode = '{' + [guid]::NewGuid().ToString().ToUpperInvariant() + '}'
Invoke-Com $summary 'Property' 'SetProperty' @(9, $packageCode) | Out-Null
Invoke-Com $summary 'Persist' 'InvokeMethod' $null | Out-Null
Invoke-Com $db 'Commit' 'InvokeMethod' $null | Out-Null
[ordered]@{ installFiles = $files; failLate = $sequence; installFinalize = $finalize; packageCodeOfB = $packageCodeOfB; packageCode = $packageCode } | ConvertTo-Json -Compress
# Nothing is released here on purpose: the copy is closed by this process's end (see above), not by a release that
# might miss one object.
`;

/**
 * Opens `path` for reading and writing with no sharing at all, as a signer must have it, and closes it at once, in a
 * process of its own. Tried for up to `waitMs`: the round's own holders are closed for certain before this runs (the
 * change script's process has ended), so a wait here can only be something outside the round, which on a runner is
 * its antivirus scanning a file just written; the attempts and the time are returned, so that such a wait shows in
 * the log instead of being hidden.
 */
async function exclusiveAccess(
  path: string,
  waitMs = 10_000,
): Promise<{ ok: boolean; attempts: number; ms: number; error: string }> {
  const script = String.raw`param([string] $Path, [int] $WaitMs)
$watch = [Diagnostics.Stopwatch]::StartNew(); $attempts = 0; $error1 = ''
while ($true) {
    $attempts++
    try {
        [IO.File]::Open($Path, 'Open', 'ReadWrite', 'None').Dispose()
        [ordered]@{ ok = $true; attempts = $attempts; ms = $watch.ElapsedMilliseconds; error = $error1 } | ConvertTo-Json -Compress
        exit 0
    } catch {
        $e = $_.Exception; while ($null -ne $e.InnerException) { $e = $e.InnerException }
        if ($error1 -eq '') { $error1 = $e.Message }
        if ($watch.ElapsedMilliseconds -ge $WaitMs) {
            [ordered]@{ ok = $false; attempts = $attempts; ms = $watch.ElapsedMilliseconds; error = $error1 } | ConvertTo-Json -Compress
            exit 1
        }
        Start-Sleep -Milliseconds 250
    }
}`;
  const scriptFile = join(dirname(path), 'exclusive-access.ps1');
  writeFileSync(scriptFile, script);
  const r = await command('pwsh', [
    '-NoProfile',
    '-NonInteractive',
    '-File',
    scriptFile,
    '-Path',
    path,
    '-WaitMs',
    String(waitMs),
  ]);
  try {
    const parsed = JSON.parse(r.stdout.trim().split(/\r?\n/).pop() ?? '') as {
      ok: boolean;
      attempts: number;
      ms: number;
      error: string;
    };
    return { ...parsed, ok: parsed.ok && r.code === 0 };
  } catch {
    return { ok: false, attempts: 0, ms: 0, error: `the check could not run: ${r.output.trim()}` };
  }
}

/**
 * What `makeFailingCopy` did to the copy: the change script's own report, the differences found when the committed
 * copy was read back (`readBack`; none when the copy is what the round says) and the exclusive-access check.
 */
export interface FailingCopy {
  readonly copy: string;
  readonly installFiles: number;
  readonly failLate: number;
  readonly installFinalize: number;
  readonly packageCodeOfB: string;
  readonly packageCode: string;
  readonly differences: readonly string[];
  readonly exclusive: { ok: boolean; attempts: number; ms: number; error: string };
}

/**
 * The failing package without its signature: the change script in a process of its own, which has ended when this
 * goes on; the committed copy read back read-only in a second process; then the copy opened for exclusive access in
 * a third. Needs no certificate: the local check runs it on a package built on a developer machine.
 */
export async function makeFailingCopy(msi: string, folder: string): Promise<FailingCopy> {
  mkdirSync(folder, { recursive: true });
  const copy = join(folder, basename(msi));
  const scriptFile = join(folder, 'make-failing.ps1');
  writeFileSync(scriptFile, FAILING_SCRIPT);
  const r = await command('pwsh', [
    '-NoProfile',
    '-NonInteractive',
    '-File',
    scriptFile,
    '-Msi',
    msi,
    '-Copy',
    copy,
  ]);
  expect(r.code === 0, `the failing package could not be made (the change script):\n${r.output}`);
  const facts = lastJson(r.stdout) as
    Omit<FailingCopy, 'copy' | 'exclusive' | 'differences'> | undefined;
  expect(
    facts !== undefined,
    `the failing package could not be made (the change script did not report what it did):\n${r.output}`,
  );
  // The change script's process has ended and its output is read (command resolves on 'close'). What it says it did
  // is then read back from the committed copy by another process, read-only, against the real package.
  const differences = await readBack(msi, copy, facts);
  // Both processes have ended: nothing of the round holds the copy now.
  const exclusive = await exclusiveAccess(copy);
  return { copy, ...facts, differences, exclusive };
}

/** The last line of `stdout` as JSON, or `undefined` when there is none or it is not JSON. */
function lastJson(stdout: string): unknown {
  try {
    return JSON.parse(stdout.trim().split(/\r?\n/).pop() ?? '') as unknown;
  } catch {
    return undefined;
  }
}

/**
 * `readBack`'s script: opens the real package and the copy read-only (msiOpenDatabaseModeReadOnly) and prints one
 * JSON line: each one's package code (summary property 9) and the row count of every table, and for the copy the
 * sequence of InstallFiles, YankiCiFailLate and InstallFinalize and YankiCiFailLate's CustomAction row. Table names
 * are quoted with the grave accent, built from its code so that this text needs none.
 */
const READBACK_SCRIPT = String.raw`param([string] $Msi, [string] $Copy)
$ErrorActionPreference = 'Stop'
function Invoke-Com($Object, [string] $Name, [string] $Kind, [object[]] $Arguments) {
    return $Object.GetType().InvokeMember($Name, $Kind, $null, $Object, $Arguments)
}
$q = [string][char]96
$installer = New-Object -ComObject WindowsInstaller.Installer
# Returns the rows as one array of arrays (the leading comma keeps it whole): a caller does not wrap it in @() again.
function Get-Rows($Db, [string] $Sql, [int] $Fields) {
    $view = Invoke-Com $Db 'OpenView' 'InvokeMethod' @($Sql)
    Invoke-Com $view 'Execute' 'InvokeMethod' $null | Out-Null
    $rows = @()
    while ($null -ne ($row = Invoke-Com $view 'Fetch' 'InvokeMethod' $null)) {
        $values = @(); for ($f = 1; $f -le $Fields; $f++) { $values += [string](Invoke-Com $row 'StringData' 'GetProperty' @($f)) }
        $rows += ,$values
    }
    Invoke-Com $view 'Close' 'InvokeMethod' $null | Out-Null
    return ,$rows
}
function Read-Package([string] $Path) {
    $db = Invoke-Com $installer 'OpenDatabase' 'InvokeMethod' @($Path, 0)
    $summary = Invoke-Com $db 'SummaryInformation' 'GetProperty' @(0)
    $tables = [ordered]@{}
    foreach ($t in (Get-Rows $db 'SELECT Name FROM _Tables' 1)) {
        $tables[$t[0]] = (Get-Rows $db ('SELECT * FROM ' + $q + $t[0] + $q) 1).Count
    }
    $sequence = [ordered]@{}
    foreach ($r in (Get-Rows $db "SELECT Action, Sequence FROM InstallExecuteSequence WHERE Action = 'InstallFiles' OR Action = 'YankiCiFailLate' OR Action = 'InstallFinalize'" 2)) {
        $sequence[$r[0]] = [int]$r[1]
    }
    $action = Get-Rows $db "SELECT Type, Source, Target FROM CustomAction WHERE Action = 'YankiCiFailLate'" 3
    return [ordered]@{
        packageCode = [string](Invoke-Com $summary 'Property' 'GetProperty' @(9))
        tables = $tables
        sequence = $sequence
        action = if ($action.Count -eq 1) { [ordered]@{ type = [int]$action[0][0]; source = $action[0][1]; target = $action[0][2] } } else { $null }
    }
}
[ordered]@{ original = (Read-Package $Msi); copy = (Read-Package $Copy) } | ConvertTo-Json -Compress -Depth 5
`;

interface PackageRead {
  packageCode: string;
  tables: Record<string, number>;
  sequence: Record<string, number>;
  action: { type: number; source: string; target: string } | null;
}

/**
 * The committed copy read back in a process of its own, after the change script's process ended, and compared with
 * what that script reported and with the real package: its package code is the one reported and not B's; the late
 * action is in CustomAction (type 1058, `cmd.exe /c exit 1`) and in InstallExecuteSequence at the reported place,
 * between InstallFiles and InstallFinalize; every table has as many rows as in B but CustomAction and
 * InstallExecuteSequence, which have one more each. Returns the differences (none: the copy is what the round says).
 */
async function readBack(
  msi: string,
  copy: string,
  facts: Omit<FailingCopy, 'copy' | 'exclusive' | 'differences'>,
): Promise<string[]> {
  const scriptFile = join(dirname(copy), 'read-back.ps1');
  writeFileSync(scriptFile, READBACK_SCRIPT);
  const r = await command('pwsh', [
    '-NoProfile',
    '-NonInteractive',
    '-File',
    scriptFile,
    '-Msi',
    msi,
    '-Copy',
    copy,
  ]);
  const read = lastJson(r.stdout) as { original: PackageRead; copy: PackageRead } | undefined;
  if (r.code !== 0 || read === undefined)
    return [`the copy could not be read back (exit ${String(r.code)}): ${r.output.trim()}`];
  const out: string[] = [];
  const { original: b, copy: c } = read;
  if (c.packageCode !== facts.packageCode)
    out.push(`package code ${c.packageCode}, the script reported ${facts.packageCode}`);
  if (c.packageCode === b.packageCode) out.push(`package code ${c.packageCode} is B's`);
  if (b.packageCode !== facts.packageCodeOfB)
    out.push(`B's package code ${b.packageCode}, the script reported ${facts.packageCodeOfB}`);
  const at = c.sequence.YankiCiFailLate;
  if (at !== facts.failLate)
    out.push(`YankiCiFailLate at ${String(at)}, the script reported ${String(facts.failLate)}`);
  if (
    c.sequence.InstallFiles !== facts.installFiles ||
    c.sequence.InstallFinalize !== facts.installFinalize
  )
    out.push(
      `InstallFiles ${String(c.sequence.InstallFiles)} and InstallFinalize ${String(c.sequence.InstallFinalize)}, the script reported ${String(facts.installFiles)} and ${String(facts.installFinalize)}`,
    );
  if (
    c.action?.type !== 1058 ||
    c.action.source !== 'TARGETDIR' ||
    c.action.target !== '"[SystemFolder]cmd.exe" /c exit 1'
  )
    out.push(`YankiCiFailLate's CustomAction row is ${JSON.stringify(c.action)}`);
  for (const name of new Set([...Object.keys(b.tables), ...Object.keys(c.tables)])) {
    const more = name === 'CustomAction' || name === 'InstallExecuteSequence' ? 1 : 0;
    const want = (b.tables[name] ?? -1) + more;
    if (b.tables[name] === undefined || c.tables[name] !== want)
      out.push(
        `table ${name}: ${String(c.tables[name] ?? 'missing')} row(s), B has ${String(b.tables[name] ?? 'none')}`,
      );
  }
  return out;
}

/**
 * The round's throw-away failing package (case `installfailed`): a copy of `msi` with one deferred custom action
 * (type 1058: `cmd.exe /c exit 1`) sequenced just before InstallFinalize, so the installation fails while its script
 * runs: after Restart Manager closed the running application (InstallValidate), after A was removed and B's files were
 * written, so that only the rollback puts A back into INSTALLDIR before the fatal-error action starts it. The copy gets
 * a package code of its own (the real B keeps its own and is installed later in the run). The database is changed
 * through Windows Installer's own automation object in a process that has ended before anything else opens the copy
 * (`makeFailingCopy`); the copy must then open for exclusive access; only then is it signed again by the run's
 * signer (`DESKTOP_CI_SIGNER`, Sign-DesktopPackage.ps1), in a process of its own. The real package is not touched.
 * A step that fails throws a message naming that step.
 */
async function failingPackage(msi: string, folder: string): Promise<FailingCopy> {
  const signer = process.env.DESKTOP_CI_SIGNER;
  expect(signer !== undefined && signer !== '', 'DESKTOP_CI_SIGNER is not set');
  const made = await makeFailingCopy(msi, folder);
  expect(
    made.differences.length === 0,
    `the failing package's copy is not what the round says (read back after the change script ended): ${made.differences.join('; ')}`,
  );
  expect(
    made.exclusive.ok,
    `the failing package's copy is still in use after the change script's process ended (${String(made.exclusive.attempts)} attempt(s) in ${String(made.exclusive.ms)} ms): ${made.exclusive.error}`,
  );
  const sign = join(desktopRoot, '..', '..', '..', 'deploy', 'desktop', 'Sign-DesktopPackage.ps1');
  const r = await command('pwsh', [
    '-NoProfile',
    '-NonInteractive',
    '-File',
    sign,
    '-Path',
    made.copy,
    '-CertificateThumbprint',
    signer,
  ]);
  expect(
    r.code === 0,
    `the failing package could not be signed:
${r.output}`,
  );
  return made;
}

/**
 * Runs a program to its end (or `timeoutMs`); its exit code, its output (stdout and stderr as they came) and its
 * stdout alone (what a caller parses: a warning on stderr must not become the last line of a JSON report). Resolves on
 * `close`, which Node emits after `exit` once the child's stdio streams have ended: at `exit` the pipes may still hold
 * output that has not been read. A program whose own child inherited the pipes and outlives it (none of the round's
 * parsed scripts has one) would hold `close` back: 10 s after `exit` the result is returned with what was read, and
 * the output says so.
 */
function command(
  file: string,
  args: readonly string[],
  timeoutMs = 10 * 60_000,
): Promise<{ code: number; output: string; stdout: string }> {
  return new Promise((ok) => {
    const p = spawn(file, args, { windowsHide: true });
    let output = '';
    let stdout = '';
    p.stdout.setEncoding('utf8');
    p.stderr.setEncoding('utf8');
    p.stdout.on('data', (d: string) => {
      stdout += d;
      output += d;
    });
    p.stderr.on('data', (d: string) => (output += d));
    let code: number | undefined;
    let settled = false;
    let grace: ReturnType<typeof setTimeout> | undefined;
    const timer = setTimeout(() => p.kill(), timeoutMs);
    const done = (note = '') => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      if (grace !== undefined) clearTimeout(grace);
      ok({ code: code ?? -1, output: output + note, stdout });
    };
    p.on('exit', (c) => {
      code = c ?? -1;
      grace = setTimeout(() => {
        done('\n(its output was still open 10 s after it exited: what was read is shown)');
      }, 10_000);
    });
    p.on('close', (c) => {
      code ??= c ?? -1;
      done();
    });
    p.on('error', () => {
      code = -1;
      done();
    });
  });
}

/**
 * A command line for the diagnosis. The shell's and WebView2's command lines carry paths, switches and the browser's
 * own handles (the IPC pipe and shared-memory handles, the hosted-app id): none is a secret, the handles are replaced
 * all the same, and a line is cut at 700 characters.
 */
function redact(line: string | null): string {
  if (line === null) return '(command line not readable)';
  return line
    .replace(
      /(--(?:mojo-named-platform-channel-pipe|mojo-platform-channel-handle|field-trial-handle|metrics-shmem-handle|shared-files)=)\S+/g,
      '$1<handle>',
    )
    .replace(/(\/pfhostedapp:)\S+/g, '$1<id>')
    .slice(0, 700);
}

/** The ProductVersion of an executable, as Windows reads it. */
async function fileVersion(exe: string): Promise<string> {
  const r = await command('powershell.exe', [
    '-NoProfile',
    '-NonInteractive',
    '-Command',
    `(Get-Item -LiteralPath '${exe.replace(/'/g, "''")}').VersionInfo.ProductVersion`,
  ]);
  return r.code === 0 ? r.stdout.trim() : '';
}

/**
 * Windows Installer's own record in the Application event log since `since` (epoch ms): event 11722 (a custom action
 * failed: its text names the action, "Action <name>, location: ..., command: ...") and event 1033 (an installation
 * ended: "Installation success or error status: <code>"). Read so that the failing case can say where the
 * installation failed, which the shell cannot see (it quit while the installer ran).
 */
async function installerRecord(
  since: number,
): Promise<{ failedActions: string[]; statuses: number[] }> {
  const r = await command('powershell.exe', [
    '-NoProfile',
    '-NonInteractive',
    '-Command',
    `@(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'MsiInstaller'; Id = 11722, 1033; StartTime = [DateTimeOffset]::FromUnixTimeMilliseconds(${String(Math.floor(since))}).LocalDateTime } -ErrorAction SilentlyContinue | Sort-Object TimeCreated | Select-Object Id, Message) | ConvertTo-Json -Compress`,
  ]);
  let events: { Id: number; Message: string | null }[] = [];
  try {
    const parsed = JSON.parse(r.stdout.trim() || '[]') as unknown;
    events = (Array.isArray(parsed) ? parsed : [parsed]) as typeof events;
  } catch {
    // Not readable: the case says it saw nothing.
  }
  const failedActions = events
    .filter((e) => e.Id === 11722)
    .map((e) => {
      // The round's own action is recognised anywhere in the text (the wording of 11722 is Windows Installer's, not
      // ours); another action by the documented "Action <name>," form; else the raw text, shortened, so that a
      // wording the round did not expect shows in the log instead of failing the case on a guess.
      const message = e.Message ?? '';
      if (message.includes('YankiCiFailLate')) return 'YankiCiFailLate';
      return (
        /Action ([A-Za-z0-9_.]+),/.exec(message)?.[1] ??
        `(action not named: "${message.replace(/\s+/g, ' ').slice(0, 300)}")`
      );
    });
  const statuses = events
    .filter((e) => e.Id === 1033)
    .map((e) => Number.parseInt(/status: (\d+)/.exec(e.Message ?? '')?.[1] ?? '-1', 10));
  return { failedActions, statuses };
}

/** How many yanki-desktop.exe processes run. */
async function desktopProcesses(): Promise<number> {
  const r = await command('powershell.exe', [
    '-NoProfile',
    '-NonInteractive',
    '-Command',
    '@(Get-CimInstance Win32_Process -Filter "Name=\'yanki-desktop.exe\'").Count',
  ]);
  const n = Number.parseInt(r.stdout.trim(), 10);
  return Number.isNaN(n) ? -1 : n;
}

/**
 * The yanki-desktop.exe processes that run, with their command lines (empty when Windows gives none). `known` is false
 * when the list could not be read (PowerShell's exit code was not 0 or its output was not the expected JSON): the
 * caller then says so instead of failing with a parse error.
 */
async function desktopCommandLines(): Promise<{
  known: boolean;
  exit: number;
  list: { pid: number; commandLine: string }[];
}> {
  const r = await command('powershell.exe', [
    '-NoProfile',
    '-NonInteractive',
    '-Command',
    '@(Get-CimInstance Win32_Process -Filter "Name=\'yanki-desktop.exe\'" | Select-Object ProcessId,CommandLine) | ConvertTo-Json -Compress',
  ]);
  if (r.code !== 0) return { known: false, exit: r.code, list: [] };
  try {
    const parsed = JSON.parse(r.stdout.trim() || '[]') as unknown;
    const items = (Array.isArray(parsed) ? parsed : [parsed]) as unknown[];
    const list = items.map((item) => {
      const p = item as { ProcessId?: unknown; CommandLine?: unknown } | null;
      if (typeof p?.ProcessId !== 'number') throw new Error('no process id');
      return {
        pid: p.ProcessId,
        commandLine: typeof p.CommandLine === 'string' ? p.CommandLine : '',
      };
    });
    return { known: true, exit: r.code, list };
  } catch {
    return { known: false, exit: r.code, list: [] };
  }
}

/** The shell's switches a command line carries (the path, which may name a user, is left out). */
function restartSwitches(commandLine: string): string {
  const found = ['--restarted', '--background', '--after-update'].filter((s) =>
    new RegExp(` ${s}(\\s|$)`).test(commandLine),
  );
  return commandLine === ''
    ? 'no command line'
    : found.length === 0
      ? 'none of --restarted, --background, --after-update'
      : found.join(' ');
}

function readJson(path: string): Record<string, unknown> | undefined {
  try {
    return JSON.parse(readFileSync(path, 'utf8')) as Record<string, unknown>;
  } catch {
    return undefined;
  }
}

async function regValue(keyPath: string, name: string): Promise<string> {
  const r = await command('reg', ['query', keyPath, '/v', name]);
  const line = r.stdout.split(/\r?\n/).find((l) => l.includes(name));
  const value = line?.split('REG_SZ')[1]?.trim();
  expect(value !== undefined && value !== '', `${keyPath}\\${name} is not set`);
  return value;
}
