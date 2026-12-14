// A call in the shell (bridge version 2, ring.rs; docs/m5-plan.md K7, T14 (a), (c), (d), (e); README, "Arama"). No node:
// the media scenarios' two loopback origins (probe/servers.ts), A pinned. The shell runs hidden and muted; the ring's
// notification is recorded (`seam.ring`, with its XML in the test run's log) and a second launch stands for Windows: a
// press, a dismissal, a notification not shown (`--test-toast-*`). The tray's question is recorded too
// (`--test-quit-answer`). Nothing is shown on screen, no notification is raised, no question is asked.
import { setTimeout as sleep } from 'node:timers/promises';
import { createHash } from 'node:crypto';
import { expect, OWN_DESKTOP, shellVersion, waitUntil } from './lib.ts';
import type { Entry } from './lib.ts';
import { fresh, withMediaShell, withPair } from './media.ts';
import type { Run } from './media.ts';
import { envelope, makeKey, manifest } from './update.ts';

interface Ctx {
  readonly out: string;
  log(line: string): void;
}

type Scenario = (ctx: Ctx) => Promise<Record<string, unknown>>;

/** A call id per step (UUIDv7-shaped, as the server's). */
const callId = (n: number) => `0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a${String(n).padStart(2, '0')}`;

/** The page's texts, Turkish as a person's page would send them: they reach the notification and no log line but the test run's XML. */
const texts = (n: number, extra: Record<string, unknown> = {}) => ({
  callId: callId(n),
  title: 'Ayşe Yılmaz',
  body: 'Görüntülü arama',
  answer: 'Yanıtla',
  decline: 'Reddet',
  video: true,
  remainingMs: 45_000,
  ...extra,
});

interface Invoked {
  readonly ok: boolean;
  readonly value?: unknown;
  readonly error?: string;
}

const invoke = async (run: Run, cmd: string, args: Record<string, unknown> = {}) =>
  (await run.page.eval(`probe.invoke(${JSON.stringify(cmd)}, ${JSON.stringify(args)})`)) as Invoked;

const ring = async (run: Run, n: number, extra: Record<string, unknown> = {}) => {
  const r = await invoke(run, 'desktop_ring', { ring: texts(n, extra) });
  expect(r.ok, `desktop_ring ${String(n)}: ${String(r.error)}`);
  return r.value as { owner: string; reason: string };
};

const ringEnd = async (run: Run, n: number, reason: string) => {
  const r = await invoke(run, 'desktop_ring_end', { callId: callId(n), reason });
  expect(r.ok, `desktop_ring_end ${String(n)}: ${String(r.error)}`);
  return (r.value as { rang: boolean }).rang;
};

/** The call events the page heard for call `n`. */
const heard = async (run: Run, n: number) =>
  (
    (await run.page.eval('probe.calls')) as { callId: string; action: string; reason?: string }[]
  ).filter((e) => e.callId === callId(n));

const waitHeard = async (run: Run, n: number, action: string) => {
  await waitUntil(
    `the page heard ${action} for ${String(n)}`,
    async () => (await heard(run, n)).some((e) => e.action === action),
    15_000,
  );
};

/** The hello's answer and the page's listener for the shell's call events. */
async function ready(run: Run): Promise<Record<string, unknown>> {
  const hello = await invoke(run, 'desktop_hello');
  expect(hello.ok, `hello: ${String(hello.error)}`);
  const value = hello.value as Record<string, unknown>;
  expect(value.version === 2, `bridge version ${String(value.version)}`);
  expect((await run.page.eval('probe.listenCalls()')) === true, 'the page could not listen');
  return value;
}

const lines = (run: Run, kind: string, since: number, where: (e: Entry) => boolean = () => true) =>
  run.lines(kind, since, where);

export const ringScenarios: Record<string, Scenario> = {
  /**
   * The window hidden: the shell rings (its notification has the page's texts, two buttons and the call's id) and tells
   * the page so; Answer shows the window as the person's act and tells the page; Decline only tells it; a ring answered
   * elsewhere is withdrawn and its late event reaches nobody; a dismissal and a notification Windows did not show are
   * told to the page; two calls are kept apart; a repeat rings nothing more and answers who rings now; version 1's
   * commands answer as before.
   */
  async ring(ctx) {
    return withPair(async (pair) =>
      withMediaShell('ring', fresh(ctx, 'rg'), pair, [], async (run) => {
        const r: Record<string, unknown> = {};
        const hello = await ready(run);
        r.hello = { version: hello.version, screenShare: hello.screenShare };
        expect(
          hello.screenShare === true,
          'this runtime keeps a capture to the page: screenShare should be true',
        );
        // Version 1's command answers as before.
        const pending = await invoke(run, 'desktop_set_pending', { pending: false });
        const word = pending.value as Record<string, unknown>;
        expect(
          pending.ok && typeof word.active === 'boolean' && typeof word.seq === 'number',
          `set_pending: ${JSON.stringify(pending)}`,
        );

        // 1. Shell rings; Answer.
        let since = Date.now();
        const first = await ring(run, 1);
        expect(
          first.owner === 'shell' && first.reason === 'raised',
          `ring 1: ${JSON.stringify(first)}`,
        );
        const recorded = lines(run, 'seam.ring', since, (e) => e.tag === callId(1));
        const [n1] = recorded;
        expect(
          recorded.length === 1 && n1 !== undefined,
          `notifications for 1: ${String(recorded.length)}`,
        );
        const xml = String(n1.xml);
        expect(
          n1.buttons === 2 &&
            n1.group === 'calls' &&
            [
              'Ayşe Yılmaz',
              'Görüntülü arama',
              'Yanıtla',
              'Reddet',
              'incomingCall',
              `call=${callId(1)}&amp;action=answer`,
            ].every((s) => xml.includes(s)),
          `the notification: ${JSON.stringify(n1)}`,
        );
        expect(
          Number(n1.expiresInMs) > 45_000 && Number(n1.expiresInMs) <= 50_500,
          `expiry ${String(n1.expiresInMs)}`,
        );
        // The decision line names no text of the page's.
        const decided = lines(run, 'ring.decided', since);
        expect(
          !JSON.stringify(decided).includes('Ayşe') && decided[0]?.owner === 'shell',
          `ring.decided: ${JSON.stringify(decided)}`,
        );
        // A repeat: the first decision, no second notification.
        const again = await ring(run, 1);
        expect(
          again.owner === 'shell' && again.reason === 'repeat',
          `repeat: ${JSON.stringify(again)}`,
        );
        expect(
          lines(run, 'seam.ring', since, (e) => e.tag === callId(1)).length === 1,
          'rang twice',
        );
        since = Date.now();
        await run.shell.second(['--test-toast-activate', `call=${callId(1)}&action=answer`]);
        await waitHeard(run, 1, 'answer');
        const shown = await run.shell.waitFor(
          'window.show-suppressed',
          (e) => e.t >= since,
          10_000,
        );
        expect(shown.activate === true, `Answer is the person's act: ${JSON.stringify(shown)}`);
        expect(!(await ringEnd(run, 1, 'answered')), 'a pressed notification still rang');
        r.answer = { owner: first.owner, heard: (await heard(run, 1)).map((e) => e.action) };

        // 2. Decline: told, the window stays where it is.
        await ring(run, 2);
        since = Date.now();
        await run.shell.second(['--test-toast-activate', `call=${callId(2)}&action=decline`]);
        await waitHeard(run, 2, 'decline');
        await sleep(300);
        expect(
          lines(run, 'window.show-suppressed', since).length +
            lines(run, 'window.shown', since).length ===
            0,
          'Decline showed the window',
        );
        await ringEnd(run, 2, 'declined');

        // 3. Answered elsewhere: withdrawn; Windows' late word about it reaches nobody.
        await ring(run, 3);
        since = Date.now();
        expect(await ringEnd(run, 3, 'answered-elsewhere'), 'the ring did not ring');
        await run.shell.waitFor(
          'seam.ring-withdraw',
          (e) => e.t >= since && e.tag === callId(3) && e.present === true,
        );
        await run.shell.second(['--test-toast-dismiss', `${callId(3)}:hidden`]);
        await run.shell.waitFor('ring.event-stale', (e) => e.t >= since && e.callId === callId(3));
        expect(
          (await heard(run, 3)).length === 0,
          `withdrawn ring told: ${JSON.stringify(await heard(run, 3))}`,
        );

        // 4. Two calls at once: ending one leaves the other; its dismissal (timeout) is told.
        await ring(run, 4);
        await ring(run, 5);
        since = Date.now();
        await ringEnd(run, 4, 'cancelled');
        await sleep(200);
        const withdrawn = lines(run, 'seam.ring-withdraw', since).map((e) => e.tag);
        expect(
          withdrawn.length === 1 && withdrawn[0] === callId(4),
          `withdrawn: ${JSON.stringify(withdrawn)}`,
        );
        await run.shell.second(['--test-toast-dismiss', `${callId(5)}:timeout`]);
        await waitHeard(run, 5, 'dismissed');
        const dismissed = (await heard(run, 5)).find((e) => e.action === 'dismissed');
        expect(dismissed?.reason === 'timeout', `dismissed: ${JSON.stringify(dismissed)}`);
        await ringEnd(run, 5, 'timeout');

        // 5. Windows did not show it: the page is told and rings from then on.
        await ring(run, 6);
        await run.shell.second(['--test-toast-not-shown', callId(6)]);
        await waitHeard(run, 6, 'not-shown');
        // A repeat (a page that reads its ringing calls again) is told to ring itself, not "shell" over a silence.
        const afterNotShown = await ring(run, 6);
        expect(
          afterNotShown.owner === 'page' && afterNotShown.reason === 'repeat',
          `repeat after not-shown: ${JSON.stringify(afterNotShown)}`,
        );
        since = Date.now();
        await ringEnd(run, 6, 'ended');
        // Its notification is withdrawn although it no longer rang.
        await run.shell.waitFor(
          'seam.ring-withdraw',
          (e) => e.t >= since && e.tag === callId(6),
        );

        // 6. Refused requests.
        const bad = await invoke(run, 'desktop_ring', {
          ring: texts(7, { callId: 'a&action=answer' }),
        });
        const empty = await invoke(run, 'desktop_ring', { ring: texts(8, { title: ' ' }) });
        expect(!bad.ok && !empty.ok, `refused: ${JSON.stringify({ bad, empty })}`);

        // Nothing of the page's texts in any line but the recorded notification's XML.
        const leaked = run.shell
          .entries()
          .filter((e) => e.kind !== 'seam.ring' && JSON.stringify(e).includes('Ayşe'));
        expect(leaked.length === 0, `the caller's name in the log: ${JSON.stringify(leaked)}`);
        r.events = await run.page.eval('probe.calls.map((e) => e.action)');
        return r;
      }),
    );
  },

  /** A notification that cannot be raised (`Show` fails, as in a session without the notification platform): the page rings. */
  async 'ring-fail'(ctx) {
    return withPair(async (pair) =>
      withMediaShell('ring-fail', fresh(ctx, 'rf'), pair, ['--test-toast-fail'], async (run) => {
        await ready(run);
        const since = Date.now();
        const answer = await ring(run, 1);
        expect(
          answer.owner === 'page' && answer.reason === 'failed',
          `answer: ${JSON.stringify(answer)}`,
        );
        expect(lines(run, 'seam.ring-failed', since).length === 1, 'no failed raise');
        expect(lines(run, 'seam.ring', since).length === 0, 'a notification was recorded');
        // The decision holds for the ring: a repeat does not try again.
        const again = await ring(run, 1);
        expect(
          again.owner === 'page' && again.reason === 'repeat',
          `repeat: ${JSON.stringify(again)}`,
        );
        expect(lines(run, 'seam.ring-failed', since).length === 1, 'tried again');
        expect(!(await ringEnd(run, 1, 'cancelled')), 'a failed ring rang');
        return { answer };
      }),
    );
  },

  /**
   * The window in front and active: the page rings and no notification is raised. It needs a window on screen, so it runs
   * only on a desktop of the harness's own (the CI runner); the foreground itself is the test's stand-in
   * (`--test-presence foreground`).
   */
  async 'ring-front'(ctx) {
    if (!OWN_DESKTOP)
      return {
        skipped:
          'needs a window on screen (the CI runner, DESKTOP_REAL_FOCUS=1); this machine is not a desktop of the harness',
      };
    return withPair(async (pair) =>
      withMediaShell('ring-front', fresh(ctx, 'rr'), pair, [], async (run) => {
        await ready(run);
        await run.shell.second(['--test-show']);
        await run.shell.waitFor('test.shown');
        await run.shell.second(['--test-presence', 'foreground']);
        await run.shell.waitFor('presence', (e) => e.active === true, 15_000);
        const since = Date.now();
        const answer = await ring(run, 1);
        expect(
          answer.owner === 'page' && answer.reason === 'active',
          `answer: ${JSON.stringify(answer)}`,
        );
        expect(lines(run, 'seam.ring', since).length === 0, 'a notification beside the page');
        await ringEnd(run, 1, 'answered');
        return { answer };
      }),
    );
  },

  /**
   * K7: with a call, the tray's Quit asks once per press and quits only on yes, telling the page to leave first and
   * leaving no ring behind; `--quit` cannot ask: no question, the page is told and its beacon reaches the origin before
   * the process ends; without a call the tray's Quit asks nothing.
   */
  async 'quit-call'(ctx) {
    return withPair(async (pair) => {
      const r: Record<string, unknown> = {};
      r.tray = await withMediaShell('quit-call-1', fresh(ctx, 'q1'), pair, [], async (run) => {
        await ready(run);
        expect((await invoke(run, 'desktop_set_in_call', { callId: callId(1) })).ok, 'set_in_call');
        await ring(run, 2);
        let since = Date.now();
        await run.shell.second(['--test-tray-item', 'quit']);
        const no = await run.shell.waitFor('seam.prompt', (e) => e.t >= since, 10_000);
        expect(
          no.question === 'quit-in-call' && no.answer === false,
          `prompt: ${JSON.stringify(no)}`,
        );
        await sleep(1500);
        expect(
          run.shell.exitCode() === null && lines(run, 'process.quit', since).length === 0,
          'quit on no',
        );
        expect((await heard(run, 1)).length === 0, 'the page was told to leave on no');
        since = Date.now();
        await run.shell.second(['--test-quit-answer', 'yes']);
        await run.shell.second(['--test-tray-item', 'quit']);
        await waitUntil('the shell exited', () => run.shell.exitCode() !== null, 15_000);
        const prompts = lines(run, 'seam.prompt', 0);
        expect(prompts.length === 2, `questions: ${String(prompts.length)} (one per press)`);
        const leave = run.page.events.find((e) => e.name === 'call-leave');
        const exit = lines(run, 'process.exit', since)[0];
        expect(
          leave !== undefined && exit !== undefined && leave.t < exit.t,
          'the page was not told before the exit',
        );
        const withdrawn = lines(run, 'seam.ring-withdraw', since).map((e) => e.tag);
        expect(withdrawn.includes(callId(2)), `a ring stayed behind: ${JSON.stringify(withdrawn)}`);
        return {
          prompts: prompts.map((e) => e.answer),
          toldBeforeExitMs: Math.round(exit.t - leave.t),
        };
      });
      r.quitSwitch = await withMediaShell(
        'quit-call-2',
        fresh(ctx, 'q2'),
        pair,
        [],
        async (run) => {
          await ready(run);
          expect(
            (await invoke(run, 'desktop_set_in_call', { callId: callId(3) })).ok,
            'set_in_call',
          );
          const since = Date.now();
          const code = await run.shell.second(['--quit']);
          await waitUntil('the shell exited', () => run.shell.exitCode() !== null, 15_000);
          const exit = lines(run, 'process.exit', since)[0];
          const beacon = pair.a.beacons.find((b) => b.name === 'leave-quit' && b.at >= since);
          expect(lines(run, 'seam.prompt', 0).length === 0, '--quit asked');
          expect(code === 0, `--quit ended with ${String(code)}`);
          expect(
            exit !== undefined && beacon !== undefined && beacon.at <= exit.t,
            `the page's leave did not reach the origin before the exit: ${JSON.stringify({ beacon, exit: exit?.t })}`,
          );
          return {
            beaconBeforeExitMs: Math.round(exit.t - beacon.at),
            quitToExitMs: Math.round(exit.t - since),
          };
        },
      );
      // Windows' end of the session (the handler the window's messages call; nothing is sent to Windows): the page is
      // told within its moment, which the end does not lengthen.
      r.sessionEnd = await withMediaShell(
        'quit-call-4',
        fresh(ctx, 'q4'),
        pair,
        [],
        async (run) => {
          await ready(run);
          expect(
            (await invoke(run, 'desktop_set_in_call', { callId: callId(4) })).ok,
            'set_in_call',
          );
          const since = Date.now();
          await run.shell.second(['--test-presence', 'session-end']);
          const grace = await run.shell.waitFor(
            'presence.session-grace',
            (e) => e.t >= since,
            15_000,
          );
          const beacon = pair.a.beacons.find(
            (b) => b.name === 'leave-session-end' && b.at >= since,
          );
          expect(lines(run, 'seam.prompt', 0).length === 0, 'the end of the session asked');
          expect(
            beacon !== undefined && beacon.at <= grace.t,
            `the page's leave did not reach the origin within its moment: ${JSON.stringify({ beacon, grace: grace.t })}`,
          );
          return {
            beaconBeforeGraceEndMs: Math.round(grace.t - beacon.at),
            waitedMs: grace.waitedMs,
          };
        },
      );
      r.noCall = await withMediaShell('quit-call-3', fresh(ctx, 'q3'), pair, [], async (run) => {
        await ready(run);
        await run.shell.second(['--test-tray-item', 'quit']);
        await waitUntil('the shell exited', () => run.shell.exitCode() !== null, 15_000);
        expect(lines(run, 'seam.prompt', 0).length === 0, 'asked without a call');
        expect(
          !run.page.events.some((e) => e.name === 'call-leave'),
          'told to leave without a call',
        );
        return { asked: false };
      });
      return r;
    });
  },

  /**
   * T14 (d): a call reported as the page's work in hand (as the web application reports it, so an M4 shell holds too)
   * holds the updater's restart; the restart goes ahead when the call ends. The origin offers a release signed by a key
   * made in memory; the installer is recorded.
   */
  async 'ring-update'(ctx) {
    return withPair(async (pair) => {
      const key = makeKey();
      const bytes = Buffer.from(
        createHash('sha256').update('ring-update').digest('hex').repeat(64),
      );
      const [major, minor] = shellVersion().split('.').map(Number);
      const version = `${String(major)}.${String((minor ?? 0) + 1)}.0`;
      const signed = envelope(
        key,
        manifest(1, { version, bytes, publishedAt: new Date().toISOString() }),
      ).served;
      pair.a.routes.set('/updates/desktop/manifest', { type: 'application/json', body: signed });
      pair.a.routes.set(`/updates/desktop/packages/${version}`, {
        type: 'application/octet-stream',
        body: bytes,
      });
      const args = [
        '--test-update-key',
        key.spki.toString('base64'),
        '--test-update-first-look-ms',
        '3600000',
        '--test-update-install-kind',
        'user',
        '--test-update-trust-package',
        '--test-update-pending-poll-ms',
        '1000',
      ];
      return withMediaShell('ring-update', fresh(ctx, 'ru'), pair, args, async (run) => {
        await ready(run);
        // The page in a call: its work in hand and the call, as desktopCall.ts reports them.
        expect((await invoke(run, 'desktop_set_pending', { pending: true })).ok, 'pending');
        expect((await invoke(run, 'desktop_set_in_call', { callId: callId(1) })).ok, 'in call');
        expect((await invoke(run, 'desktop_update_check')).ok, 'look');
        const postponed = await run.shell.waitFor('update.postponed', () => true, 90_000);
        await sleep(5000);
        expect(
          lines(run, 'update.installer-recorded', 0).length === 0,
          'handed over during the call',
        );
        const endedAt = Date.now();
        await invoke(run, 'desktop_set_in_call', { callId: null });
        await invoke(run, 'desktop_set_pending', { pending: false });
        const ended = await run.shell.waitFor('update.postpone-ended', () => true, 30_000);
        const handed = await run.shell.waitFor('update.installer-recorded', () => true, 30_000);
        await waitUntil(
          'the shell exited after the hand-over',
          () => run.shell.exitCode() !== null,
          30_000,
        );
        expect(ended.reason === 'work done', `ended: ${JSON.stringify(ended)}`);
        return {
          heldMs: ended.heldMs,
          postponedAt: postponed.reason,
          handedOverAfterCallEndedMs: Math.round(handed.t - endedAt),
        };
      });
    });
  },
};

/** Scenarios of this file: no node. */
export const RING_NO_NODE: ReadonlySet<string> = new Set(Object.keys(ringScenarios));
