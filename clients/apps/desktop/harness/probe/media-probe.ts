// The desktop media probe (docs/spike-shell-media.md, part B): what only an interactive session with nobody's work on
// it can show. For a GitHub-hosted Windows runner, started by hand (.github/workflows/desktop-media-probe.yml); never
// on a person's machine: it registers the application for toasts (removed again), shows a real toast, presses its
// button and answers WebView2's screen picker through UI Automation.
//
//   PROBE_OUT=<folder> node harness/probe/media-probe.ts [facts] [ring] [picker] [ask]
//
// Every fact is a line "PROBE <name>: <value>" in the job's log. Nothing is uploaded, no secret is read, and the probe
// ends with code 0 whatever it finds: a step that cannot run says so and the next one runs.
//
// It uses the test build's switches made for it (README, "Kamera, mikrofon ve ekran paylaşımı"): `--test-real-toast`
// (the ring toast is shown by Windows), `--test-ring` / `--test-ring-end` (a second launch raises and withdraws it, no
// page command), `--test-capture-picker` (the main frame's capture goes on to the picker), `--test-title` (the window's
// title the picker lists) and the `--name=value` form of `--test-browser-arg` (a value with spaces arrives whole).

import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, rmSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import type { Shell } from '../lib.ts';
import type { Observer as ObserverT } from '../observer.ts';

// A real toast, a registration, pressed buttons and a picker that captures every window: a GitHub-hosted runner only.
// Checked before any module of the harness is loaded (the imports above are Node's own and types).
if (process.env.GITHUB_ACTIONS !== 'true' || process.env.RUNNER_ENVIRONMENT !== 'github-hosted') {
  console.log('PROBE refused: not a GitHub-hosted runner; nothing done');
  process.exit(0);
}

await import('../ts-resolve.ts');
const { freePort } = await import('../../../web/e2e/rig/server.ts');
const { launchShell, shellExe } = await import('../lib.ts');
const { Observer } = await import('../observer.ts');
const { startPair } = await import('./servers.ts');

const OUT = resolve(process.env.PROBE_OUT ?? join(process.env.RUNNER_TEMP ?? '.', 'media-probe'));
mkdirSync(OUT, { recursive: true });
const UIA = join(import.meta.dirname, 'uia.ps1');
/** The button names of the probe's ring (`ring::test_ring`, ring.rs: the product ring with the probe's texts). */
const ANSWER = 'Probe Answer';
const DECLINE = 'Probe Decline';
/** The allow button of WebView2's own permission question (en-US runner). */
const WEBVIEW_ALLOW = 'Allow';

const say = (name: string, value: unknown) => {
  console.log(`PROBE ${name}: ${typeof value === 'string' ? value : JSON.stringify(value)}`);
};

function uia(mode: string, extra: string[] = []): string {
  try {
    const out = execFileSync(
      'powershell.exe',
      [
        '-NoProfile',
        '-NonInteractive',
        '-ExecutionPolicy',
        'Bypass',
        '-File',
        UIA,
        '-Mode',
        mode,
        ...extra,
      ],
      { encoding: 'utf8', windowsHide: true, timeout: 120_000 },
    );
    for (const line of out.split(/\r?\n/)) if (line.startsWith('PROBE ')) console.log(line);
    return out;
  } catch (e) {
    say(`uia-${mode}-failed`, String(e).slice(0, 300));
    return '';
  }
}

/** A visible test shell on the pair's pinned origin, muted, with fake devices; always asked to quit. */
async function withShell(
  name: string,
  args: string[],
  body: (shell: Shell, o: ObserverT) => Promise<void>,
): Promise<void> {
  const pair = await startPair();
  const port = await freePort();
  let shell: Shell | undefined;
  let o: ObserverT | undefined;
  try {
    shell = await launchShell({
      name,
      data: join(OUT, name),
      args: [
        '--test-installed-url',
        `${pair.a.origin}/`,
        '--test-debug-port',
        String(port),
        '--test-browser-arg',
        '--mute-audio',
        '--test-browser-arg',
        '--use-fake-device-for-media-stream',
        ...args,
      ],
      visible: true,
    });
    await shell.waitFor('bridge.granted', () => true, 90_000);
    o = await Observer.open(port, pair.a.origin);
    const obs = o;
    const deadline = Date.now() + 30_000;
    while ((await obs.eval('typeof window.probe === "object"')) !== true && Date.now() < deadline)
      await sleep(200);
    await body(shell, obs);
  } catch (e) {
    say(`${name}-error`, String(e).slice(0, 300));
  } finally {
    o?.close();
    await shell?.quit().catch((e: unknown) => {
      say(`${name}-quit-error`, String(e).slice(0, 200));
    });
    await pair.a.close();
    await pair.b.close();
    rmSync(join(OUT, name), { recursive: true, force: true });
  }
}

/**
 * (2) The ring: under each registration, the shell in the tray (`--background`, its window not shown), a real ring
 * toast raised by a second launch (the shell's decision is printed: a `page` decision raises nothing), "Answer" pressed
 * through UI Automation; whether and how fast the press reached the running process with its arguments, whether the
 * window it then shows got the foreground, and the withdrawal. Then, in a fresh shell in the tray, a second ring with
 * "Decline" pressed: T14 (c) needs both buttons to reach the running process.
 */
async function ring() {
  const registrations: { name: string; mode: string | null }[] = [
    { name: 'none', mode: null },
    { name: 'shortcut', mode: 'register-shortcut' },
    { name: 'appusermodelid-key', mode: 'register-key' },
  ];
  for (const [i, reg] of registrations.entries()) {
    const id = `0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5${String(i)}`;
    uia('unregister');
    if (reg.mode !== null) uia(reg.mode, ['-Exe', shellExe]);
    await withShell(`ring-${reg.name}`, ['--background', '--test-real-toast'], async (shell) => {
      const raisedAt = Date.now();
      await shell.second(['--test-ring', id]);
      await sleep(2000);
      say(
        `ring[${reg.name}].shell`,
        shell
          .entries()
          .filter((e) => e.kind.startsWith('ring.') && e.t >= raisedAt)
          .map((e) => ({
            kind: e.kind,
            owner: e.owner,
            reason: e.reason,
            setting: e.setting,
            hresult: e.hresult,
          })),
      );
      const pressedAt = Date.now();
      uia('press', ['-Name', ANSWER, '-TimeoutSec', '15']);
      await sleep(3000);
      const action = shell.entries().find((e) => e.kind === 'ring.action' && e.t >= pressedAt - 50);
      say(
        `ring[${reg.name}].activation-reached-shell`,
        action === undefined
          ? false
          : {
              action: action.action,
              arguments: action.arguments,
              afterMs: Math.round(action.t - pressedAt),
            },
      );
      say(
        `ring[${reg.name}].window`,
        shell
          .entries()
          .filter((e) => e.kind === 'window.shown' && e.t >= pressedAt)
          .map((e) => ({ cause: e.cause, foregroundGranted: e.foregroundGranted })),
      );
      const endAt = Date.now();
      await shell.second(['--test-ring-end', id]);
      await sleep(1000);
      say(
        `ring[${reg.name}].withdrawn`,
        shell
          .entries()
          .filter(
            (e) => (e.kind === 'ring.withdrawn' || e.kind === 'ring.dismissed') && e.t >= endAt,
          )
          .map((e) => ({ kind: e.kind, ok: e.ok, reason: e.reason })),
      );
    });
    // The same ring raised again (another call id) and declined, in a fresh shell in the tray: Answer above showed the
    // window, which would make the shell decide "page" (`active`) and raise nothing.
    await withShell(
      `ring-${reg.name}-decline`,
      ['--background', '--test-real-toast'],
      async (shell) => {
        const declineId = `0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4b5${String(i)}`;
        const raisedAt = Date.now();
        await shell.second(['--test-ring', declineId]);
        await sleep(2000);
        say(
          `ring[${reg.name}].decline-decided`,
          shell
            .entries()
            .filter((e) => e.kind === 'ring.decided' && e.t >= raisedAt)
            .map((e) => ({ owner: e.owner, reason: e.reason })),
        );
        const declinedAt = Date.now();
        uia('press', ['-Name', DECLINE, '-TimeoutSec', '15']);
        await sleep(3000);
        const decline = shell
          .entries()
          .find((e) => e.kind === 'ring.action' && e.t >= declinedAt - 50);
        say(
          `ring[${reg.name}].decline-reached-shell`,
          decline === undefined
            ? false
            : {
                action: decline.action,
                arguments: decline.arguments,
                afterMs: Math.round(decline.t - declinedAt),
              },
        );
        await shell.second(['--test-ring-end', declineId]);
        await sleep(1000);
      },
    );
    uia('unregister');
  }
}

/** (3) The picker: what it lists and offers, the shell's own window chosen, and whether frames and audio arrive. */
async function picker() {
  const title = 'Yanki probe share';
  await withShell('picker', ['--test-capture-picker', '--test-title', title], async (shell, o) => {
    const pending = o.eval(`probe.gdm({ video: true, audio: true, systemAudio: 'include' }, 3000)`);
    await sleep(1500);
    uia('picker', ['-ShellPid', String(shell.child.pid ?? 0), '-Pick', title, '-TimeoutSec', '20']);
    say('picker.result', await pending);
    say(
      'picker.capture-events',
      shell
        .entries()
        .filter((e) => e.kind === 'capture.starting')
        .map((e) => ({ decision: e.decision, held: e.held, mainFrame: e.mainFrame })),
    );
  });
  // The same without a person: the source chosen by Chromium's switch (its value has spaces: the --name=value form).
  await withShell(
    'autoselect',
    [
      '--test-capture-picker',
      '--test-title',
      title,
      '--test-browser-arg',
      `--auto-select-desktop-capture-source=${title}`,
    ],
    async (_shell, o) => {
      say('autoselect.result', await o.eval(`probe.gdm({ video: true, audio: true }, 3000)`));
    },
  );
}

/**
 * (4) The policy off (`--test-media-policy 0`): the camera asked from the main frame, WebView2's own question answered
 * "Allow" through UI Automation, then asked again. Whether the second request reaches the shell's handler (a new
 * `permission` line, `ask`) or is given without it (the answer was kept for the session: no event, no line) settles
 * what operations.md 16 and the policy's help text may promise for the policy off (T14 a, "profile kaydediliyor mu").
 */
async function ask() {
  await withShell('ask', ['--test-media-policy', '0'], async (shell, o) => {
    const lines = (since: number) =>
      shell
        .entries()
        .filter((e) => e.kind === 'permission' && e.level === 'webview' && e.t >= since)
        .map((e) => ({
          device: e.device,
          answer: e.answer,
          reason: e.reason,
          notSaved: e.notSaved,
        }));
    const firstAt = Date.now();
    await o.eval(`probe.gumLater({ video: true })`);
    await sleep(2000);
    say('ask.first-handler', lines(firstAt));
    uia('press', [
      '-Name',
      WEBVIEW_ALLOW,
      '-ShellPid',
      String(shell.child.pid ?? 0),
      '-TimeoutSec',
      '15',
    ]);
    await sleep(2000);
    const first = (await o.eval('probe.pending')) as { ok?: boolean } | undefined;
    say('ask.first-result', first);
    const secondAt = Date.now();
    await o.eval(`probe.gumLater({ video: true })`);
    await sleep(3000);
    const second = lines(secondAt);
    say('ask.second-handler', second);
    say('ask.second-result', await o.eval('probe.pending'));
    say(
      'ask.answer-kept-for-session',
      first?.ok !== true
        ? 'unknown (the first question was not answered Allow)'
        : second.length === 0
          ? 'yes (no event for the second request)'
          : 'no (the handler was asked again)',
    );
  });
}

const steps: Record<string, () => Promise<void> | void> = {
  facts: () => {
    uia('facts');
    say('shell-exe-built', existsSync(shellExe));
  },
  ring,
  picker,
  ask,
};
const chosen = process.argv.slice(2);
for (const name of chosen.length > 0 ? chosen : Object.keys(steps)) {
  const step = steps[name];
  if (step === undefined) {
    say('unknown-step', name);
    continue;
  }
  try {
    await step();
  } catch (e) {
    say(`${name}-error`, String(e).slice(0, 300));
  }
}
uia('unregister');
process.exit(0);
