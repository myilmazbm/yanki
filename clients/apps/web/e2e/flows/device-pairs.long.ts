// The trial of m5-rig-device-evidence: can a page's camera be refused because of what another page does with its own
// devices at the same moment? In flow C1 the caller's camera was refused once while the other person's page, in the
// same browser process, was loading its call window (docs/m5-plan.md P63, P64, P74); openings one after another never
// failed. By hand only (rig/long.config.ts): no standard run and no CI job takes this file, and a run of all long
// files skips it: it takes hours, so each part runs only when its number is given. From clients/apps/web:
//   pnpm exec playwright test -c e2e/rig/long.config.ts device-pairs [-g <title>]
//   YANKIE2E_PAIRS   pairs per condition; none: the conditions are skipped (the answer below: 2013)
//   YANKIE2E_LANES   pairs running at once, each in browser processes of its own (default 1)
//   YANKIE2E_CALLS   real calls of the last test; none: it is skipped (the answer below: 600, 18 minutes)
// At 2013 pairs the conditions other than "within 20 ms" are about ten hours of one lane, three of them the
// five-second one's.
//
// A condition runs with its two pages in one browser process and, as the control, in two. The second page starts
// 0 to 300 ms after the first, in steps of 5 ms (two conditions: within 20 ms). The pages open plain `getUserMedia`
// with the constraints the product's library sends (features/calls/room/media.ts). The record (`pairs.jsonl` in the
// test's folder) has a line for each pair with every step's time and answer; the summary is printed. A trial records,
// it does not judge: it fails only when it could not run.
//
// Its answer (2026-12-25): no order or distance of the two pages refuses a camera. The Windows session's lock does:
// from the lock to the unlock Chromium starts no new camera in any browser that was open when the session locked
// ("NotReadableError: Could not start video source" within milliseconds; content/browser/renderer_host/media/
// video_capture_manager.cc, ConnectClient), while the microphone opens. A browser started during the lock does not
// know of it. Run the trial with the session unlocked; refusals that come and go together in every lane are a lock.
import { appendFileSync, writeFileSync } from 'node:fs';
import { setTimeout as sleep } from 'node:timers/promises';
import type { Browser, BrowserContext, Page, TestInfo } from '@playwright/test';
import { deviceLines, recordDevices } from '../rig/device-record.ts';
import type { DeviceEvent } from '../rig/device-record.ts';
import { mediaSkipReason } from '../rig/media.ts';
import { callWindow, MEDIA_WAIT, ringBox, startCall } from './calls-real.ts';
import { openConversation, send, startDirectChat, textsOf } from './chat.ts';
import { expect, MEDIA_BROWSER_ARGS, test } from './fixtures.ts';

const PAIRS = Number(process.env.YANKIE2E_PAIRS ?? '0');
const LANES = Number(process.env.YANKIE2E_LANES ?? '1');
const CALLS = Number(process.env.YANKIE2E_CALLS ?? '0');
/** The people of the real calls: the seeded users of the other flows, which do not run here. */
const FIRST_PERSON = 91;
const PEOPLE_PAIRS = 26;
const CALLS_PER_PAIR = 3;
/** A test's time limit: `each` seconds (several times what one took) for every pair of a lane or call, and ten minutes. */
const limit = (turns: number, each: number) => (600 + Math.ceil(turns) * each) * 1000;
const OFFSETS = Array.from({ length: 61 }, (_, i) => i * 5);

type What = 'list' | 'microphone' | 'camera' | 'stop';

/** One step of a page: what, and when (ms after the pair's start). */
interface Step {
  readonly what: What;
  readonly at: number;
}

interface Condition {
  readonly name: string;
  /** New browser processes for every pair: nothing of the browser's capture has run before. */
  readonly fresh?: boolean;
  /** The second page does nothing: no control in two processes. */
  readonly alone?: boolean;
  readonly first: (offset: number) => readonly Step[];
  readonly second: (offset: number) => readonly Step[];
}

/** What a call window does when it mounts: lists the devices and opens the microphone. */
const mounting = (at: number): Step[] => [
  { what: 'list', at },
  { what: 'microphone', at },
];

const CONDITIONS: readonly Condition[] = [
  {
    name: 'two cameras',
    first: () => [{ what: 'camera', at: 0 }],
    second: (offset) => [{ what: 'camera', at: offset }],
  },
  {
    // An open browser opens the fake camera in about 5 ms: here most openings overlap.
    name: 'two cameras within 20 ms',
    first: () => [{ what: 'camera', at: 0 }],
    second: (offset) => [{ what: 'camera', at: Math.round(offset / 15) }],
  },
  {
    name: 'two cameras, new browser',
    fresh: true,
    first: () => [{ what: 'camera', at: 0 }],
    second: (offset) => [{ what: 'camera', at: offset }],
  },
  {
    // C1's order: both windows open the microphone when the call is answered, the caller's camera is
    // pressed 80 ms later; the other's window comes 100 ms before to 200 ms after the caller's.
    name: 'camera while the other window mounts, new browser',
    fresh: true,
    first: () => [...mounting(100), { what: 'camera', at: 180 }],
    second: (offset) => mounting(offset),
  },
  {
    // The first page's camera stops (at 450 ms) around the moment the second opens the same device.
    name: 'camera while the other stops its own',
    first: () => [
      { what: 'camera', at: 0 },
      { what: 'stop', at: 450 },
    ],
    second: (offset) => [{ what: 'camera', at: 300 + offset }],
  },
  {
    name: 'camera within 20 ms of the stop of the other',
    first: () => [
      { what: 'camera', at: 0 },
      { what: 'stop', at: 450 },
    ],
    second: (offset) => [{ what: 'camera', at: 440 + Math.round(offset / 15) }],
  },
  {
    // One page alone: Chromium ends its capture process five seconds after its last use
    // (content/browser/video_capture_service_impl.cc); the camera is opened again around that moment.
    name: 'camera again five seconds after its stop',
    alone: true,
    first: (offset) => [
      { what: 'camera', at: 0 },
      { what: 'stop', at: 300 },
      { what: 'camera', at: 5150 + offset },
    ],
    second: () => [],
  },
];

interface Outcome {
  readonly what: What;
  readonly at: number;
  readonly ms: number;
  readonly error?: string;
}

/** Runs `steps` in the page, each at its time; the streams stay open until `closeAll`. */
function play(page: Page, start: number, steps: readonly Step[]): Promise<Outcome[]> {
  return page.evaluate(
    async ([from, plan]) => {
      const holder = globalThis as unknown as { __streams?: MediaStream[] };
      const streams = (holder.__streams ??= []);
      return Promise.all(
        plan.map(async ({ what, at }) => {
          const due = from + at;
          await new Promise((resolve) => setTimeout(resolve, Math.max(0, due - Date.now())));
          const asked = Date.now();
          const said = (error?: string) => ({
            what,
            at: asked - from,
            ms: Date.now() - asked,
            ...(error === undefined ? {} : { error }),
          });
          try {
            if (what === 'list') await navigator.mediaDevices.enumerateDevices();
            else if (what === 'stop')
              for (const stream of streams.splice(0))
                for (const track of stream.getTracks()) track.stop();
            else
              streams.push(
                await navigator.mediaDevices.getUserMedia(
                  what === 'camera'
                    ? {
                        audio: false,
                        video: {
                          deviceId: { ideal: 'default' },
                          width: 1280,
                          height: 720,
                          frameRate: 30,
                          aspectRatio: 16 / 9,
                        },
                      }
                    : {
                        audio: {
                          deviceId: { ideal: 'default' },
                          echoCancellation: true,
                          noiseSuppression: true,
                          autoGainControl: true,
                          voiceIsolation: true,
                        } as MediaTrackConstraints,
                        video: false,
                      },
                ),
              );
            return said();
          } catch (error) {
            const { name, message } = error as Error;
            return said(`${name}: ${message}`);
          }
        }),
      );
    },
    [start, steps] as const,
  );
}

const closeAll = (page: Page) =>
  page.evaluate(() => {
    const holder = globalThis as unknown as { __streams?: MediaStream[] };
    for (const stream of holder.__streams?.splice(0) ?? [])
      for (const track of stream.getTracks()) track.stop();
  });

interface Couple {
  readonly pages: readonly [Page, Page];
  close(): Promise<void>;
}

/** Two pages, each in a context of its own, in one browser process or in two. */
async function couple(
  launch: () => Promise<Browser>,
  processes: 1 | 2,
  kept: DeviceEvent[],
): Promise<Couple> {
  const one = await launch();
  const two = processes === 1 ? one : await launch();
  const open = async (browser: Browser, who: string) => {
    const context: BrowserContext = await browser.newContext({
      permissions: ['camera', 'microphone'],
    });
    await recordDevices(context, who, kept);
    // An empty document on loopback, a secure context; no request leaves the browser.
    await context.route('**/*', (route) =>
      route.fulfill({ contentType: 'text/html', body: '<!doctype html><title>pair</title>' }),
    );
    const page = await context.newPage();
    await page.goto('http://127.0.0.1:1/');
    return page;
  };
  return {
    pages: [await open(one, 'first'), await open(two, 'second')],
    async close() {
      await one.close();
      if (two !== one) await two.close();
    },
  };
}

/** Prints and keeps the refusals and the tracks that ended, from the recorder itself. */
function summary(testInfo: TestInfo, title: string, kept: readonly DeviceEvent[], pairs: string) {
  const bad = kept.filter(({ what }) => / refused | ended by itself /.test(what));
  const opened = kept.filter(({ what }) => what.includes(' opened ')).length;
  const lines = [
    `${title}: ${pairs}, ${String(opened)} opened, ${String(bad.length)} refused or ended`,
    ...deviceLines(bad),
  ];
  writeFileSync(testInfo.outputPath('summary.txt'), lines.join('\n'));
  for (const line of lines.slice(0, 40)) console.info(`[trial] ${line}`);
}

for (const condition of CONDITIONS)
  for (const processes of condition.alone === true ? ([1] as const) : ([1, 2] as const)) {
    const title = `${condition.name}: ${processes === 1 ? 'one browser process' : 'two browser processes'}`;
    test(title, async ({ playwright }, testInfo) => {
      test.skip(!(PAIRS > 0), 'takes hours: runs only with YANKIE2E_PAIRS');
      // The five-second condition takes about 5.5 s a pair, the others less than 4.
      test.setTimeout(limit(PAIRS / LANES, 15));
      const launch = () =>
        playwright.chromium.launch({
          channel: 'msedge',
          headless: true,
          args: [...MEDIA_BROWSER_ARGS],
        });
      const kept: DeviceEvent[] = [];
      const record = testInfo.outputPath('pairs.jsonl');
      let next = 0;
      const lane = async () => {
        let now: Couple | undefined;
        try {
          while (next < PAIRS) {
            const pair = next++;
            const offset = OFFSETS[pair % OFFSETS.length] ?? 0;
            now ??= await couple(launch, processes, kept);
            const [first, second] = now.pages;
            const start = Date.now() + 60;
            const answers = await Promise.all([
              play(first, start, condition.first(offset)),
              play(second, start, condition.second(offset)),
            ]);
            appendFileSync(record, `${JSON.stringify({ pair, offset, start, answers })}\n`);
            await Promise.all([closeAll(first), closeAll(second)]);
            if (condition.fresh === true) {
              await now.close();
              now = undefined;
            }
          }
        } finally {
          await now?.close();
        }
      };
      await Promise.all(Array.from({ length: LANES }, lane));
      summary(testInfo, title, kept, `${String(PAIRS)} pairs`);
    });
  }

// What C1 does, again and again: a real call, the caller's camera pressed as soon as its window is there and the
// answer went out (0 to 300 ms later), while the other person's page loads and mounts its call window.
test('real calls: the camera pressed while the other window loads', async ({
  person,
  pageGuard,
}, testInfo) => {
  test.skip(!(CALLS > 0), 'runs only with YANKIE2E_CALLS');
  test.skip(mediaSkipReason() !== null, mediaSkipReason() ?? '');
  test.setTimeout(limit(CALLS, 20));
  const record = testInfo.outputPath('pairs.jsonl');
  let refused = 0;
  // Any context of the person: the same people come back in new ones (rig/device-record.ts).
  const isOf = ({ page }: DeviceEvent, whose: number) =>
    page.startsWith(`person ${String(whose)},`) || page.startsWith(`person ${String(whose)} (`);
  // Two people make a few calls and go: the node limits how often one person may start a call.
  for (let call = 0; call < CALLS; call += CALLS_PER_PAIR) {
    const caller = FIRST_PERSON + 2 * ((call / CALLS_PER_PAIR) % PEOPLE_PAIRS);
    const [ada, can] = await Promise.all([
      person(caller, { node: 'media' }),
      person(caller + 1, { node: 'media' }),
    ]);
    const t = textsOf(ada);
    const conversationId = await startDirectChat(ada.page, t, can.displayName);
    await send(ada.page, t, 'Seni bir dakikalığına arıyorum.');
    const adaWindow = callWindow(ada.page, t, can.displayName);
    const camera = adaWindow.getByRole('button', { name: t.callKit('camera'), exact: true });
    for (let n = call; n < Math.min(CALLS, call + CALLS_PER_PAIR); n += 1) {
      const offset = OFFSETS[n % OFFSETS.length] ?? 0;
      // Loaded anew: the call window's parts come from the node again, as in C1.
      await can.page.goto('/');
      await openConversation(can.page, t, conversationId);
      await startCall(ada.page, t, conversationId);
      await expect(camera).toHaveAttribute('aria-pressed', 'false', { timeout: MEDIA_WAIT });
      const ring = ringBox(can.page, ada.displayName);
      await ring
        .getByRole('button', { name: t.callKit('answer'), exact: true })
        .click({ timeout: MEDIA_WAIT });
      const answered = Date.now();
      await sleep(offset);
      const before = pageGuard.devices.length;
      await camera.click();
      const pressed = Date.now() - answered;
      const settled = () => pageGuard.devices.slice(before).filter((event) => isOf(event, caller));
      await expect
        .poll(() => settled().some(({ what }) => / (opened|refused) /.test(what)), {
          timeout: MEDIA_WAIT,
        })
        .toBe(true);
      if (settled().some(({ what }) => what.includes(' refused '))) refused += 1;
      else await expect(camera).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
      await expect(callWindow(can.page, t, ada.displayName)).toBeVisible({ timeout: MEDIA_WAIT });
      appendFileSync(
        record,
        `${JSON.stringify({ call: n, offset, answered, pressed, events: deviceLines(pageGuard.devices.slice(before)) })}\n`,
      );
      await adaWindow.getByRole('button', { name: t.callKit('leave'), exact: true }).click();
      await expect(adaWindow).toBeHidden({ timeout: MEDIA_WAIT });
      await expect(callWindow(can.page, t, ada.displayName)).toBeHidden({ timeout: MEDIA_WAIT });
    }
    await ada.context.close();
    await can.context.close();
  }
  summary(
    testInfo,
    'real calls',
    pageGuard.devices,
    `${String(CALLS)} calls, ${String(refused)} camera refusals`,
  );
});
