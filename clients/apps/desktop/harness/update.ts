// The update round (docs/m4-plan.md T5, T6; README "Güncelleme turu"): releases signed by a key made in memory for the
// run, published on the run's node with `yanki updates publish | withdraw`, and the shell's answers.
//
// `update` (this machine, the test build): the positive case up to the hand-over to the installer (the test build's
// installer records the command instead of running it; the package's Authenticode check is replaced by
// `--test-update-trust-package`, because a signed package exists only on the CI runner), the same over the second
// path (`--test-update-no-devtools`: WinHTTP), the start after an update, and the refusals: a changed package,
// another signer (a file this machine already has, validly signed by somebody else, with the real check), an older
// sequence replayed, a withdrawn release, a manifest for another product, a key the shell does not trust; and IT's
// per-machine copy, which downloads nothing. How the installer ends while the shell watches it (the test build's
// installer ends with the code `--test-update-installer-exit` gives, or keeps running): 1618 keeps the application and
// the package and hands it over again later; 1625 keeps the application, says "failed" and offers one more try in the
// tray menu, once a day.
//
// `updatereal` (a CI runner only, where installing is allowed): the real installation, the real signatures and the
// real installer (exit line 5): version A installed for the runner's user, refusals, the installer refusing under a
// machine policy, the update to B, and an older version offered to B. Its inputs and cases: `updateReal` below.
import {
  createHash,
  createPrivateKey,
  createPublicKey,
  generateKeyPairSync,
  sign,
} from 'node:crypto';
import type { KeyObject } from 'node:crypto';
import { existsSync, readFileSync, readdirSync, rmSync, writeFileSync, mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { spawn } from 'node:child_process';
import { expect, profileProcesses, readLog, waitUntil, withShell } from './lib.ts';
import type { Entry, Shell } from './lib.ts';
import type { Context } from './scenarios.ts';

const sha256 = (bytes: Buffer) => createHash('sha256').update(bytes).digest('hex');
const PACKAGE_PREFIX = '/updates/desktop/packages/';
const MANIFEST = '/updates/desktop/manifest';

/** A P-256 key made in memory: its SubjectPublicKeyInfo (the shell's `--test-update-key`) and its `keyId`. */
interface UpdateKey {
  readonly privateKey: KeyObject;
  readonly spki: Buffer;
  readonly keyId: string;
}

function makeKey(): UpdateKey {
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  return keyOf(privateKey, publicKey.export({ type: 'spki', format: 'der' }));
}

function keyOf(privateKey: KeyObject, spki: Buffer): UpdateKey {
  return { privateKey, spki, keyId: sha256(spki).slice(0, 16) };
}

interface Release {
  readonly version: string;
  readonly bytes: Buffer;
  readonly publishedAt: string;
}

/** The canonical manifest `yanki updates sign` writes (key order, no white space). */
function manifest(sequence: number, offer: Release | null, product = 'yanki-desktop'): Buffer {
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
function envelope(key: UpdateKey, bytes: Buffer): { served: Buffer; file: Buffer } {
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
  return results;
}

/** Bytes that do not compress to nothing (a stand-in package). */
function randomish(size: number): Uint8Array {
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
 * hand-over does not wait for a quiet moment); the release build looks 20 s to 3 min after it starts. In order:
 * 1. `changedpackage`: a signed manifest whose package arrives with one byte changed: refused on its SHA-256.
 * 2. `unknownkey`: a manifest signed by a key the build does not trust: refused.
 * 3. `othersigner`: a package validly signed and trusted on this runner, by a certificate the build does not pin:
 *    refused by the real Authenticode check and the pin.
 * 4. `installrefused`: version B published on the run's node, Windows Installer disabled by machine policy
 *    (`DisableMSI` = 2): the installer refuses at once, the five-second watch sees the real code, the application stays.
 *    The policy is removed and the attempt is forgotten (the shell's update state is deleted) before the next case.
 * 5. `positive`: B is found, verified (manifest signature, SHA-256, Authenticode and pinned signer), handed to
 *    `msiexec` while the shell holds the file, installed, and started with `--after-update`; the shell's data stays.
 * 6. `olderversion`: B running, a validly signed manifest with a higher sequence offers A: nothing is downloaded.
 * Then B is uninstalled. Each case is written to `<out>/cases.json` as it ends (the job's summary reads it).
 * Inputs (environment): `DESKTOP_UPDATE_MSI_A`, `DESKTOP_UPDATE_MSI_B`, `DESKTOP_UPDATE_MSI_OTHER` (B signed by the
 * other certificate), `DESKTOP_UPDATE_VERSION_A`, `DESKTOP_UPDATE_VERSION_B`, `DESKTOP_UPDATE_KEY_FILE` (the PKCS#8 DER,
 * base64, of the key whose public half the builds trust; made by the job for this run). Never on a developer's machine.
 */
export async function updateReal(ctx: Context): Promise<Record<string, unknown>> {
  const env = process.env;
  expect(
    env.CI === 'true' && env.DESKTOP_UPDATE_REAL === '1',
    'updatereal runs on a CI runner only (CI=true, DESKTOP_UPDATE_REAL=1)',
  );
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
  const privateKey = createPrivateKey({
    key: Buffer.from(readFileSync(need('DESKTOP_UPDATE_KEY_FILE'), 'utf8').trim(), 'base64'),
    format: 'der',
    type: 'pkcs8',
  });
  const key = keyOf(
    privateKey,
    createPublicKey(privateKey).export({ type: 'spki', format: 'der' }),
  );
  const stranger = makeKey();
  const { rig } = ctx;
  const bytesA = readFileSync(msiA);
  const bytesB = readFileSync(msiB);
  const bytesOther = readFileSync(msiOther);
  const releaseA: Release = {
    version: versionA,
    bytes: bytesA,
    publishedAt: new Date().toISOString(),
  };
  const releaseB: Release = {
    version: versionB,
    bytes: bytesB,
    publishedAt: new Date().toISOString(),
  };

  const cases: { name: string; expected: string; observed: string; ok: boolean }[] = [];
  const casesFile = join(ctx.out, 'cases.json');
  const record = (name: string, expected: string, observed: string, ok: boolean) => {
    cases.push({ name, expected, observed, ok });
    writeFileSync(casesFile, JSON.stringify({ versionA, versionB, cases }, null, 2));
    ctx.log(`${ok ? 'ok  ' : 'FAIL'} ${name}: ${observed}`);
    expect(ok, `${name}: expected ${expected}; observed ${observed}`);
  };
  /** Runs one case; a wait that times out or a step that throws is recorded as the case's failure. */
  const attempt = async (
    name: string,
    expected: string,
    body: () => Promise<{ observed: string; ok: boolean }>,
  ) => {
    let outcome: { observed: string; ok: boolean };
    try {
      outcome = await body();
    } catch (error) {
      outcome = { observed: error instanceof Error ? error.message : String(error), ok: false };
    }
    record(name, expected, outcome.observed, outcome.ok);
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

  /** The installed product build, started as start at sign-in starts it; its entries in the shell's own log. */
  const start = (name: string) => {
    ctx.log(`${name}: starting the installed shell`);
    const startedAt = Date.now();
    const child = spawn(exe, ['--background'], { stdio: 'ignore', windowsHide: true });
    let exited: number | null = null;
    child.on('exit', (code) => {
      exited = code ?? -1;
    });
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
  /** Asks every running copy to quit (the single-instance channel), then waits for it and its WebView2 processes. */
  const quit = async () => {
    await command(exe, ['--quit'], 30_000);
    await waitUntil('the shell exited', async () => (await desktopProcesses()) === 0, 60_000);
    const profile = join(local, 'WebView2');
    await waitUntil(
      'its WebView2 processes exited',
      async () => (await profileProcesses(profile)) === 0,
      60_000,
    );
  };
  const handedOver = (p: Product) => p.entries().some((e) => e.kind === 'update.handed-over');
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
  /** One look of the installed shell against what the front serves, ended by a refusal; nothing is handed over. */
  const refusal = (name: string, expected: string, step: string, reason: string) =>
    attempt(name, expected, async () => {
      const p = start(name);
      try {
        const begin = await p.waitFor('update.start', () => true, 60_000);
        const end = await endOfLook(p);
        return {
          observed: `${describe(end)}; the build trusts ${String(begin.keys)} key(s) and pins ${String(begin.signers)} signer(s); handed over: ${handedOver(p) ? 'yes' : 'no'}`,
          ok:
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

  // 1. The bytes that arrive are not the signed ones (one byte changed, same length). The manifest names A's package
  // bytes (not B's), so that the refusal it leaves behind (the same hash is not downloaded again for a day) does not
  // touch B.
  const changed = Buffer.from(bytesA);
  changed[4096] = (changed[4096] ?? 0) ^ 1;
  served(envelope(key, manifest(1, { ...releaseA, version: versionB })).served, changed);
  await refusal(
    'changedpackage',
    'refused at package: sha256; nothing handed over',
    'package',
    'sha256',
  );

  // 2. Signed by a key the build does not trust.
  served(envelope(stranger, manifest(2, releaseB)).served, bytesB);
  await refusal('unknownkey', 'refused at manifest: unknown key', 'manifest', 'unknown key');

  // 3. Signed by another certificate under the same trusted root: the chain is good, the signer is not the pinned one.
  served(envelope(key, manifest(2, { ...releaseB, bytes: bytesOther })).served, bytesOther);
  await refusal(
    'othersigner',
    'refused at package: signer (Authenticode valid, signer not pinned)',
    'package',
    'signer',
  );
  rig.front.intercept = null;

  // B on the node, as an operator publishes it (docs/operations.md 15.2).
  const envelopeFile = join(ctx.out, 'envelope-3.json');
  writeFileSync(envelopeFile, envelope(key, manifest(3, releaseB)).file);
  const published = await rig.cli(
    ['updates', 'publish', '--envelope', envelopeFile, '--package', msiB],
    [`Yanki:Updates:TrustedKeyIds:0=${key.keyId}`],
  );
  record(
    'published',
    'yanki updates publish exits 0',
    `exit ${String(published.code)}`,
    published.code === 0,
  );

  // 4. The installer refuses at once (Windows Installer disabled by machine policy): the five-second watch sees the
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
          const failed = p.entries().some((e) => e.kind === 'update.state' && e.state === 'failed');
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

  // 5. The update itself.
  await attempt(
    'positive',
    `${versionA} -> ${versionB}: downloaded through WebView2 (route devtools), handed over while the shell held the package, installed, started with --after-update in the tray; the shell's data kept`,
    async () => {
      const pinBefore = readJson(join(local, 'state.json'))?.pin;
      const profileBefore = existsSync(join(local, 'WebView2'));
      const p = start('positive');
      try {
        const handed = await p.waitFor('update.handed-over', () => true, lookTimeout);
        const underWay = await p.waitFor('update.installer-running', () => true, 60_000);
        // T5: WebView2's own network stack carries the package; WinHTTP is only the fallback after the first path
        // errors, so a fallback here fails the case and names that error.
        const download = p
          .entries()
          .find((e) => e.kind === 'update.package' && e.route !== undefined);
        const route = download?.route;
        const firstPathError = download?.firstPathError;
        await waitUntil('version A quit for the installer', () => p.exitCode() !== null, 60_000);
        const applied = await p.waitFor(
          'update.applied',
          (e) => e.version === versionB,
          10 * 60_000,
        );
        const restarted = p
          .entries()
          .find((e) => e.kind === 'update.start' && e.afterUpdate === true);
        const runningB = await fileVersion(exe);
        const pinAfter = readJson(join(local, 'state.json'))?.pin;
        const pinKept =
          pinAfter !== undefined && JSON.stringify(pinBefore) === JSON.stringify(pinAfter);
        const profileKept = profileBefore && existsSync(join(local, 'WebView2'));
        return {
          observed: [
            `handed over ${text(handed.version)} (download route ${text(route)}${firstPathError === undefined || firstPathError === null ? '' : `, first path failed: ${text(firstPathError)}`})`,
            `installer under way at ${text(underWay.ms)} ms`,
            `started with --after-update: ${restarted === undefined ? 'no' : 'yes'}, in the tray: ${restarted?.background === true ? 'yes' : 'no'}`,
            `applied ${text(applied.version)}, installed file version ${runningB}`,
            `pinned origin kept: ${pinKept ? 'yes' : 'no'}`,
            `WebView2 profile kept: ${profileKept ? 'yes' : 'no'}`,
          ].join('; '),
          ok:
            route === 'devtools' &&
            restarted?.background === true &&
            runningB === versionB &&
            pinKept &&
            profileKept,
        };
      } finally {
        await quit();
      }
    },
  );

  // 6. An older version, validly signed and offered as the newest (a higher sequence): nothing is downloaded.
  served(envelope(key, manifest(4, releaseA)).served);
  const since = Date.now();
  await attempt(
    'olderversion',
    `${versionA} offered to ${versionB} as the newest: not newer, nothing downloaded or handed over`,
    async () => {
      const old = start('olderversion');
      try {
        const end = await endOfLook(old);
        const packages = rig.front.requests.filter(
          (r) => r.at >= since && r.path.startsWith(PACKAGE_PREFIX),
        );
        return {
          observed: `${describe(end)}${end.offered === undefined ? '' : ` (offered ${text(end.offered)})`}; package requests ${String(packages.length)}; handed over: ${handedOver(old) ? 'yes' : 'no'}`,
          ok:
            end.kind === 'update.current' &&
            end.offered === versionA &&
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
  return { versionA, versionB, cases };
}

/** Runs a program to its end (or `timeoutMs`); its exit code and its output. */
function command(
  file: string,
  args: readonly string[],
  timeoutMs = 10 * 60_000,
): Promise<{ code: number; output: string }> {
  return new Promise((ok) => {
    const p = spawn(file, args, { windowsHide: true });
    let output = '';
    p.stdout.on('data', (d: Buffer) => (output += d.toString()));
    p.stderr.on('data', (d: Buffer) => (output += d.toString()));
    const timer = setTimeout(() => p.kill(), timeoutMs);
    p.on('exit', (code) => {
      clearTimeout(timer);
      ok({ code: code ?? -1, output });
    });
    p.on('error', () => {
      clearTimeout(timer);
      ok({ code: -1, output });
    });
  });
}

/** The ProductVersion of an executable, as Windows reads it. */
async function fileVersion(exe: string): Promise<string> {
  const r = await command('powershell.exe', [
    '-NoProfile',
    '-NonInteractive',
    '-Command',
    `(Get-Item -LiteralPath '${exe.replace(/'/g, "''")}').VersionInfo.ProductVersion`,
  ]);
  return r.code === 0 ? r.output.trim() : '';
}

/** How many yanki-desktop.exe processes run. */
async function desktopProcesses(): Promise<number> {
  const r = await command('powershell.exe', [
    '-NoProfile',
    '-NonInteractive',
    '-Command',
    '@(Get-CimInstance Win32_Process -Filter "Name=\'yanki-desktop.exe\'").Count',
  ]);
  const n = Number.parseInt(r.output.trim(), 10);
  return Number.isNaN(n) ? -1 : n;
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
  const line = r.output.split(/\r?\n/).find((l) => l.includes(name));
  const value = line?.split('REG_SZ')[1]?.trim();
  expect(value !== undefined && value !== '', `${keyPath}\\${name} is not set`);
  return value;
}
