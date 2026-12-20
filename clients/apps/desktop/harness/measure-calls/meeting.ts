// Exit lines 5 and 6 (docs/m5-plan.md 1.3, section 6, T9, P43 g, P57 b): a meeting of 25. The 24 others are real
// pages of the installed Edge with fake devices, each publishing its camera (three layers) and sound, their own call
// window minimised (a publisher subscribes to no video: on this one machine their decoding would only crowd the
// processor that their encoders and the shell need). The shell's test build is the 25th and the host. The run:
//   1. everyone joins; the media server must hold 25 with 24 cameras of three layers and 24 microphones;
//   2. line 5 with 25 present: the grid and the speaker view decode what they show and nothing else (bytes from people
//      off screen stay zero, P43), a browser's screen share is seen large by the shell, the host's controls (mute one,
//      make and unmake a co-host) work and are seen by the server and the media server;
//   3. line 6: every view the product offers (grid, speaker, a share on screen, the minimised window) is held for
//      MEASURE_VIEW_MINUTES (10); at its end the shell's memory is read by M4's method (the sum of the private working
//      sets of its process tree, no DevTools client attached), then the view is checked again and the publishers'
//      health is read from their own send statistics;
//   4. the host removes one (line 5's last control), seen by the server and the media server.
// MEASURE_DRAWING=software gives WebView2 --disable-gpu; MEASURE_PUBLISHERS lowers the count only for a trial run.
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { chromium } from 'playwright-core';
import type { Browser, Locator } from 'playwright-core';
import { MEDIA_BROWSER_ARGS } from '../../../web/e2e/flows/fixtures.ts';
import meetingTr from '../../../web/src/features/calls/meeting/i18n.tr.ts';
import { processTree } from '../budgets.ts';
import type { CallRig } from '../callrig.ts';
import { attach, expect, Failure, profileProcesses, waitUntil } from '../lib.ts';
import { diagnose } from './calls.ts';
import { liveKitParticipants } from './livekit.ts';
import type { LiveKitParticipant } from './livekit.ts';
import { disturbed, logicalProcessors, machineSampler, rigRoots } from './machine.ts';
import { contextParty, drawing, edgeParty, fresh, shellParty } from './parties.ts';
import type { Party } from './parties.ts';
import { PROBE } from './probe.ts';
import type { OutboundStream, StreamStats } from './probe.ts';

const STEP_MS = 60_000;
const TITLE = 'Ölçüm toplantısı';
/** The flows' switch: screen sharing offers the calling tab only (src/features/calls/room/media.ts). */
const SHARE_THIS_TAB_KEY = 'yanki.call.shareThisTab';
/** The memory limit of line 6 (plan-v1 section 6). */
const LIMIT_MB = 600;
/** Target frame rate of each simulcast layer (livekit-client 2.26 presets: h180 and h360 at 20, h720 at 30). */
const LAYER_FPS: Record<string, number> = { q: 20, h: 20, f: 30 };
/** The shell's window: a full-HD monitor's size, off every screen (1200 x 800 held 12 tiles, not T9's 16). */
const BOUNDS = '20000,20000,1920,1080';
/** Publishers per shared Edge process (below Chromium's 16 microphone streams per browser). */
const PER_BROWSER = 8;
/**
 * A layer is healthy at this share of its target frame rate or more, the target capped by the camera's own rate (the
 * fake camera gives 20 frames a second, so the 30 of h720 cannot be reached by any sender here).
 */
const HEALTHY_SHARE = 0.8;

/** A meeting catalog text with its placeholders filled (the source language; the people's pages are Turkish). */
function mt(key: keyof typeof meetingTr, values: Record<string, string | number> = {}): string {
  const raw = meetingTr[key] as unknown;
  const text = typeof raw === 'string' ? raw : (raw as { other: string }).other;
  return text.replace(/\{(\w+)\}/g, (_, k: string) => String(values[k] ?? `{${k}}`));
}

const windowOf = (p: Party) =>
  p.page.getByRole('region', { name: p.t.callRoom('windowLabel', { name: TITLE }) });

async function post(rig: CallRig, ordinal: number, path: string, body: unknown): Promise<unknown> {
  const r = await fetch(`${rig.nodeUrl}${path}`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${rig.token(ordinal)}`, 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
  const text = await r.text();
  if (!r.ok) throw new Failure(`POST ${path}: ${String(r.status)} ${text.slice(0, 300)}`);
  return text === '' ? null : (JSON.parse(text) as unknown);
}

async function toggleOn(window: Locator, name: string): Promise<void> {
  const button = window.getByRole('button', { name, exact: true });
  await waitUntil(
    `${name} button`,
    async () => (await button.getAttribute('aria-pressed')) !== null,
    STEP_MS,
  );
  // A control whose device is opening ignores presses by design (aria-disabled, "Opening"): wait for it.
  await waitUntil(
    `${name} takes presses`,
    async () => (await button.getAttribute('aria-disabled')) !== 'true',
    STEP_MS,
  );
  if ((await button.getAttribute('aria-pressed')) === 'false') await button.click();
  await waitUntil(
    `${name} on`,
    async () => (await button.getAttribute('aria-pressed')) === 'true',
    STEP_MS,
  );
}

/** Opens the link, joins past the check, waits for the meeting's views. */
async function joinMeeting(p: Party, link: string): Promise<void> {
  await p.page.goto(link);
  const check = p.page.locator('[data-call-window="check"]');
  await check.waitFor({ timeout: STEP_MS });
  await check.getByRole('button', { name: p.t.callRoom('checkJoin'), exact: true }).click();
  await windowOf(p).locator('[data-meeting]').waitFor({ timeout: STEP_MS });
}

/** A publisher: joined, camera and microphone on, its window minimised (it subscribes to no video then). */
async function publish(p: Party, link: string): Promise<void> {
  await joinMeeting(p, link);
  try {
    await toggleOn(windowOf(p), p.t.callKit('camera'));
    await toggleOn(windowOf(p), p.t.callKit('microphone'));
  } catch (error) {
    throw new Failure(`${p.label}: ${String(error)}: ${JSON.stringify(await diagnose(p))}`);
  }
  await windowOf(p)
    .getByRole('button', { name: p.t.callRoom('minimise'), exact: true })
    .click();
  await p.page.locator('[data-call-window="minimised"]').waitFor({ timeout: STEP_MS });
}

/** The media server's view: everyone there, each publisher's camera in three layers and a microphone. */
async function present(
  rig: CallRig,
  room: string,
  publishers: readonly Party[],
): Promise<LiveKitParticipant[]> {
  let list: LiveKitParticipant[] = [];
  await waitUntil(
    'the media server holds everyone, cameras in three layers and microphones',
    async () => {
      list = await liveKitParticipants(rig.runDir, room);
      if (list.length !== publishers.length + 1) return false;
      return publishers.every((p) => {
        const lk = list.find((x) => x.identity === p.who.userId);
        return (
          lk !== undefined &&
          lk.tracks.some((t) => t.source === 'CAMERA' && t.layers === 3 && !t.muted) &&
          lk.tracks.some((t) => t.source === 'MICROPHONE' && !t.muted)
        );
      });
    },
    STEP_MS * 2,
  );
  return list;
}

/** The shell's tiles on screen now: remote cameras by identity, and shared screens by their sharer's identity. */
const SHOWN = `(() => {
  const keys = [...document.querySelectorAll('[data-meeting] [data-call-tile]')].map((e) => e.getAttribute('data-call-tile') || '');
  return { cameras: keys.filter((k) => k !== '' && k !== 'self' && !k.endsWith(':screen')),
    screens: keys.filter((k) => k.endsWith(':screen')).map((k) => k.slice(0, -7)), self: keys.includes('self'),
    view: document.querySelector('[data-meeting]') === null ? 'none' : 'meeting',
    minimised: document.querySelector('[data-call-window="minimised"]') !== null,
    visibility: document.visibilityState };
})()`;

interface Shown {
  readonly cameras: string[];
  readonly screens: string[];
  readonly self: boolean;
  readonly minimised: boolean;
  readonly visibility: string;
}

interface Received {
  bytes: number;
  frames: number;
  width: number;
  height: number;
  audio: number;
  /** Video streams that brought bytes in the window. */
  videoStreams: number;
}

/**
 * Video bytes and frames received from each participant sid over `ms`, and the largest frame size seen. Streams whose
 * sender the probe could not name are under `''`.
 */
async function receivedOver(
  evaluate: (e: string) => Promise<unknown>,
  ms: number,
): Promise<Map<string, Received>> {
  const a = (await evaluate(PROBE.streams)) as StreamStats;
  await sleep(ms);
  const b = (await evaluate(PROBE.streams)) as StreamStats;
  const out = new Map<string, Received>();
  // Per received stream: what it got in the window (a stream that started in it counts from zero; one that ended in
  // it is gone from the second reading and is not counted).
  const was = new Map(a.inbound.map((x) => [x.id, x]));
  for (const x of b.inbound) {
    const p = was.get(x.id);
    const e = out.get(x.participant) ?? {
      bytes: 0,
      frames: 0,
      width: 0,
      height: 0,
      audio: 0,
      videoStreams: 0,
    };
    if (x.kind === 'video') {
      const got = x.bytes - (p?.bytes ?? 0);
      if (got > 0) e.videoStreams += 1;
      e.bytes += got;
      e.frames += x.frames - (p?.frames ?? 0);
      e.width = Math.max(e.width, x.width);
      e.height = Math.max(e.height, x.height);
    } else e.audio += x.samples - (p?.samples ?? 0);
    out.set(x.participant, e);
  }
  return out;
}

/**
 * P43: the shell decodes the videos it shows and nothing else. From its own statistics over five seconds: every
 * camera or screen on screen sends decoded frames; nobody off screen sends a video byte. Audio of everyone arrives.
 */
async function onlyShown(
  rig: CallRig,
  room: string,
  evaluate: (e: string) => Promise<unknown>,
  everyone: readonly string[],
): Promise<Record<string, unknown>> {
  // The view settles first (subscriptions follow the tiles on screen).
  await sleep(3000);
  const shown = (await evaluate(SHOWN)) as Shown;
  const sids = new Map(
    (await liveKitParticipants(rig.runDir, room)).map((p) => [p.identity, p.sid]),
  );
  const got = await receivedOver(evaluate, 5000);
  const on = new Set([...shown.cameras, ...shown.screens]);
  const frames = (id: string) => got.get(sids.get(id) ?? '-')?.frames ?? 0;
  const bytes = (id: string) => got.get(sids.get(id) ?? '-')?.bytes ?? 0;
  const decodedShown = [...on].filter((id) => frames(id) > 0);
  const bytesFromHidden = everyone.filter((id) => !on.has(id) && bytes(id) > 0);
  // Video whose sender the probe could not name (its track missing from the track-to-stream map) would pass the line
  // above unseen: the check cannot see what it cannot attribute, so such bytes fail the view.
  const unknown = got.get('');
  expect(
    (unknown?.bytes ?? 0) === 0,
    `the shell received ${String(unknown?.videoStreams ?? 0)} video stream(s) (${String(unknown?.bytes ?? 0)} bytes) from a sender the probe could not name`,
  );
  const heard = everyone.filter((id) => (got.get(sids.get(id) ?? '-')?.audio ?? 0) > 0).length;
  const sizes = [...on].map((id) => {
    const g = got.get(sids.get(id) ?? '-');
    return `${String(g?.width ?? 0)}x${String(g?.height ?? 0)}`;
  });
  return {
    shownCameras: shown.cameras.length,
    shownScreens: shown.screens.length,
    selfTile: shown.self,
    minimised: shown.minimised,
    visibility: shown.visibility,
    decodedShown: decodedShown.length,
    shownNotDecoded: [...on].filter((id) => frames(id) === 0).length,
    bytesFromHidden: bytesFromHidden.length,
    unknownVideoStreams: unknown?.videoStreams ?? 0,
    heardOf: `${String(heard)}/${String(everyone.length)}`,
    videoKBps: Math.round([...got.values()].reduce((n, g) => n + g.bytes, 0) / 5 / 1024),
    sizes,
  };
}

interface Health {
  readonly publisher: string;
  readonly layers: {
    rid: string;
    active: boolean;
    fps: number;
    width: number;
    limitation: string;
  }[];
  readonly cpuLimitedSeconds: number;
  readonly sourceFps: number;
  readonly audioPacketsPerS: number;
  readonly healthy: boolean;
  readonly why: string[];
}

/** One publisher's send statistics over `ms`: frame rate per layer, the processor limitation, audio sent. */
async function healthOf(p: Party, ms: number): Promise<Health> {
  const a = await p.page.evaluate<StreamStats>(PROBE.streams);
  await sleep(ms);
  const b = await p.page.evaluate<StreamStats>(PROBE.streams);
  const s = (b.at - a.at) / 1000;
  const key = (x: OutboundStream) => `${x.kind}:${String(x.ssrc)}`;
  const before = new Map(a.outbound.map((x) => [key(x), x]));
  // The camera's layers (a sharer's screen is judged by nothing here: its rate follows the screen's changes).
  const video = b.outbound.filter((x) => x.source === 'camera');
  const layers = video.map((x) => {
    const was = before.get(key(x));
    return {
      rid: x.rid,
      active: x.active,
      fps: Math.round(((x.frames - (was?.frames ?? x.frames)) / s) * 10) / 10,
      width: x.width,
      limitation: x.limitation,
      cpu: x.cpuSeconds - (was?.cpuSeconds ?? x.cpuSeconds),
    };
  });
  const audio = b.outbound
    .filter((x) => x.kind === 'audio')
    .reduce((n, x) => n + x.packets - (before.get(key(x))?.packets ?? x.packets), 0);
  const why: string[] = [];
  if (layers.length !== 3) why.push(`${String(layers.length)} video layers`);
  for (const l of layers) {
    if (l.limitation === 'cpu' || l.cpu > 0) why.push(`${l.rid}: limited by the processor`);
    const target = Math.min(LAYER_FPS[l.rid] ?? 30, b.sourceFps > 0 ? b.sourceFps : 30);
    if (l.active && l.fps < HEALTHY_SHARE * target) why.push(`${l.rid}: ${String(l.fps)} fps`);
  }
  if (audio <= 0) why.push('no audio sent');
  return {
    publisher: p.label,
    layers: layers.map(({ cpu: _cpu, ...l }) => l),
    cpuLimitedSeconds: Math.round(layers.reduce((n, l) => n + l.cpu, 0) * 10) / 10,
    sourceFps: b.sourceFps,
    audioPacketsPerS: Math.round((audio / s) * 10) / 10,
    healthy: why.length === 0,
    why,
  };
}

async function healthAll(publishers: readonly Party[]): Promise<Record<string, unknown>> {
  const all = await Promise.all(publishers.map((p) => healthOf(p, 10_000)));
  const active = (rid: string) =>
    all.filter((h) => h.layers.some((l) => l.rid === rid && l.active)).length;
  const fps = (rid: string) =>
    all.flatMap((h) => h.layers.filter((l) => l.rid === rid && l.active).map((l) => l.fps));
  const range = (v: number[]) => (v.length === 0 ? null : [Math.min(...v), Math.max(...v)]);
  return {
    healthy: all.filter((h) => h.healthy).length,
    of: all.length,
    activeLayers: { q: active('q'), h: active('h'), f: active('f') },
    fpsRange: { q: range(fps('q')), h: range(fps('h')), f: range(fps('f')) },
    cpuLimitedPublishers: all.filter(
      (h) => h.cpuLimitedSeconds > 0 || h.layers.some((l) => l.limitation === 'cpu'),
    ).length,
    audioPacketsPerS: range(all.map((h) => h.audioPacketsPerS)),
    unhealthy: all.filter((h) => !h.healthy).map((h) => ({ publisher: h.publisher, why: h.why })),
    each: all,
  };
}

/** The shell's memory by M4's method: the private working sets of its process tree, nothing of DevTools attached. */
async function memoryOf(shellPid: number, data: string): Promise<Record<string, unknown>> {
  const tree = await processTree(shellPid);
  const ofProfile = await profileProcesses(join(data, 'WebView2'));
  const inTree = tree.filter((p) => p.name.toLowerCase() === 'msedgewebview2.exe').length;
  const mb = (n: number) => +(n / 1048576).toFixed(1);
  return {
    privateWorkingSetMB: mb(tree.reduce((a, p) => a + p.privateWorkingSet, 0)),
    workingSetMB: mb(tree.reduce((a, p) => a + p.workingSet, 0)),
    privateBytesMB: mb(tree.reduce((a, p) => a + p.privateBytes, 0)),
    processes: tree.length,
    webview2InTree: inTree,
    webview2OfProfile: ofProfile,
    byProcess: tree.map((p) => ({ name: p.name, privateWorkingSetMB: mb(p.privateWorkingSet) })),
  };
}

/** The server's seat of `userId` in the call (role and state, as the API names them). */
async function seatOf(
  rig: CallRig,
  host: number,
  callId: string,
  userId: string,
): Promise<{ role?: string; state?: string } | undefined> {
  const r = await rig.api(host, `/api/v1/calls/${callId}`);
  const call = (
    r.body as { call?: { participants?: { userId: string; role?: string; state?: string }[] } }
  ).call;
  return call?.participants?.find((p) => p.userId === userId);
}

/** Opens the shell's people list and a person's menu, chooses `item`. */
async function hostAction(shell: Party, target: Party, item: string): Promise<void> {
  const window = windowOf(shell);
  const list = shell.page.locator('[data-meeting-people]');
  if (!(await list.isVisible())) {
    await window.getByRole('button', { name: /^Katılımcılar \(\d+\)$/ }).click();
    await list.waitFor({ timeout: STEP_MS });
  }
  const row = list.locator(`[data-meeting-person="${target.who.userId}"]`);
  await row.scrollIntoViewIfNeeded();
  await row
    .getByRole('button', { name: mt('tileActions', { name: target.who.displayName }), exact: true })
    .click();
  await shell.page.getByRole('menuitem', { name: item, exact: true }).click();
}

async function closePeople(shell: Party): Promise<void> {
  const list = shell.page.locator('[data-meeting-people]');
  if (await list.isVisible()) {
    await list.getByRole('button', { name: mt('closePeople'), exact: true }).click();
    await list.waitFor({ state: 'hidden', timeout: STEP_MS });
  }
}

/** The view buttons of the shell's meeting window: grid or speaker (the button names the other one). */
async function setLayout(shell: Party, layout: 'grid' | 'speaker'): Promise<void> {
  const window = windowOf(shell);
  const want = layout === 'grid' ? mt('layoutGrid') : mt('layoutSpeaker');
  const button = window.getByRole('button', { name: want, exact: true });
  if (await button.isVisible()) await button.click();
  // The button now offers the other layout.
  const other = layout === 'grid' ? mt('layoutSpeaker') : mt('layoutGrid');
  await window.getByRole('button', { name: other, exact: true }).waitFor({ timeout: STEP_MS });
}

export async function meeting(
  rig: CallRig,
  first: number,
  ctx: { readonly out: string; log(line: string): void },
): Promise<Record<string, unknown>> {
  const software = process.env.MEASURE_DRAWING === 'software';
  const minutes = Number(process.env.MEASURE_VIEW_MINUTES ?? '10');
  const count = Number(process.env.MEASURE_PUBLISHERS ?? '24');
  const views = (process.env.MEASURE_VIEWS ?? 'grid,speaker,share,small').split(',');
  const record: Record<string, unknown> = {
    drawing: software ? 'software (--disable-gpu)' : 'hardware',
    minutesPerView: minutes,
    publishersAsked: count,
    logicalProcessors: logicalProcessors(),
  };
  const save = () => {
    writeFileSync(join(ctx.out, 'meeting.json'), JSON.stringify(record, null, 2));
  };
  const sampler = machineSampler(rigRoots(rig.runDir));
  const data = fresh('mm');
  let shell = await shellParty(rig, first, 'measure-meeting', data, { software, bounds: BOUNDS });
  const shellPid = shell.shell?.child.pid ?? 0;
  const publishers: Party[] = [];
  const browsers: Browser[] = [];
  try {
    record.shell = await drawing(shell.context, shell.page, shell.browser);
    const created = (await post(rig, first, '/api/v1/meetings', {
      requestId: crypto.randomUUID(),
      title: TITLE,
      webinar: false,
    })) as { call: { id: string; secret: string } };
    const callId = created.call.id;
    const link = `${rig.nodeUrl}/meet/${callId}#${created.call.secret}`;
    await joinMeeting(shell, link);
    ctx.log('the shell (host) joined');

    // The sharer in a browser of its own (it accepts a capture of its own tab only); the others in browsers of
    // PER_BROWSER contexts each: one browser process opens at most 16 microphone streams (Chromium's audio manager;
    // the 16th context of one browser was refused its microphone, "in use", on the first trial).
    const sharer = await edgeParty(rig, first + 1, fresh('mp'), {
      args: ['--auto-accept-this-tab-capture'],
      viewport: { width: 960, height: 600 },
    });
    publishers.push(sharer);
    for (let i = 2; i <= count; i++) {
      if ((i - 2) % PER_BROWSER === 0) {
        const launched = await chromium.launch({
          channel: 'msedge',
          headless: true,
          args: [...MEDIA_BROWSER_ARGS],
        });
        browsers.push(launched);
      }
      const current = browsers.at(-1);
      if (current === undefined) throw new Failure('no browser');
      publishers.push(await contextParty(current, rig, first + i, { width: 800, height: 500 }));
    }
    record.publisherBrowsers = browsers.length + 1;
    record.publisherBrowser = await drawing(sharer.context, sharer.page);
    const joinedAt = Date.now();
    for (let i = 0; i < publishers.length; i += 4)
      await Promise.all(publishers.slice(i, i + 4).map((p) => publish(p, link)));
    const lk = await present(rig, callId, publishers);
    record.joined = {
      seconds: Math.round((Date.now() - joinedAt) / 1000),
      mediaServerParticipants: lk.length,
      camerasInThreeLayers: lk.filter((p) =>
        p.tracks.some((t) => t.source === 'CAMERA' && t.layers === 3),
      ).length,
      microphones: lk.filter((p) => p.tracks.some((t) => t.source === 'MICROPHONE')).length,
    };
    ctx.log(`joined: ${JSON.stringify(record.joined)}`);
    record.healthAtJoin = await healthAll(publishers);
    save();

    const everyone = publishers.map((p) => p.who.userId);
    const evalShell = (e: string) => shell.page.evaluate(e);
    // Line 5: the views decode what they show (grid, then speaker), the share is seen large, host controls.
    const line5: Record<string, unknown> = {};
    await setLayout(shell, 'grid');
    line5.grid = await onlyShown(rig, callId, evalShell, everyone);
    await setLayout(shell, 'speaker');
    line5.speaker = await onlyShown(rig, callId, evalShell, everyone);
    await setLayout(shell, 'grid');
    ctx.log(`line 5 views: ${JSON.stringify(line5)}`);

    const startShare = async () => {
      await sharer.page.evaluate((k) => {
        localStorage.setItem(k, '1');
      }, SHARE_THIS_TAB_KEY);
      await sharer.page
        .getByRole('button', { name: sharer.t.callKit('returnToCall'), exact: true })
        .click();
      await toggleOn(windowOf(sharer), sharer.t.callKit('screenShare'));
      await windowOf(sharer)
        .getByRole('button', { name: sharer.t.callRoom('minimise'), exact: true })
        .click();
      // The shell shows the share large (the speaker view with the share in the large tile).
      await waitUntil(
        'the shell shows the share',
        async () => ((await evalShell(SHOWN)) as Shown).screens.includes(sharer.who.userId),
        STEP_MS,
      );
    };
    const stopShare = async () => {
      await sharer.page
        .getByRole('button', { name: sharer.t.callKit('returnToCall'), exact: true })
        .click();
      const button = windowOf(sharer).getByRole('button', {
        name: sharer.t.callKit('screenShare'),
        exact: true,
      });
      if ((await button.getAttribute('aria-pressed')) === 'true') await button.click();
      await windowOf(sharer)
        .getByRole('button', { name: sharer.t.callRoom('minimise'), exact: true })
        .click();
      await waitUntil(
        'the share is gone from the shell',
        async () => ((await evalShell(SHOWN)) as Shown).screens.length === 0,
        STEP_MS,
      );
    };
    await startShare();
    line5.share = await onlyShown(rig, callId, evalShell, everyone);
    await stopShare();

    // Host controls: mute one, make and unmake a co-host (the removal comes at the end, with everyone measured).
    const target = publishers[2] ?? publishers[0];
    if (target === undefined) throw new Failure('no publisher');
    await hostAction(shell, target, mt('mute'));
    await waitUntil(
      'the media server holds the muted microphone',
      async () =>
        (await liveKitParticipants(rig.runDir, callId))
          .find((p) => p.identity === target.who.userId)
          ?.tracks.some((t) => t.source === 'MICROPHONE' && t.muted) === true,
      STEP_MS,
    );
    // The target's own window is restored for the change: the notice of it is drawn in the meeting's views.
    await target.page
      .getByRole('button', { name: target.t.callKit('returnToCall'), exact: true })
      .click();
    await hostAction(shell, target, mt('makeCohost'));
    await waitUntil(
      'the server holds the co-host',
      async () => (await seatOf(rig, first, callId, target.who.userId))?.role === 'cohost',
      STEP_MS,
    );
    const toldMade = await target.page
      .getByText(mt('madeCohost'))
      .first()
      .waitFor({ timeout: STEP_MS })
      .then(() => true)
      .catch(() => false);
    await hostAction(shell, target, mt('unmakeCohost'));
    await waitUntil(
      'the server holds the co-host undone',
      async () => (await seatOf(rig, first, callId, target.who.userId))?.role === 'participant',
      STEP_MS,
    );
    const toldUnmade = await target.page
      .getByText(mt('unmadeCohost'))
      .first()
      .waitFor({ timeout: STEP_MS })
      .then(() => true)
      .catch(() => false);
    await windowOf(target)
      .getByRole('button', { name: target.t.callRoom('minimise'), exact: true })
      .click();
    await closePeople(shell);
    line5.hostControls = {
      muted: 'the media server holds the target microphone muted',
      cohost: 'made and unmade; the server held each',
      targetTold: { made: toldMade, unmade: toldUnmade },
      presentDuring: (await liveKitParticipants(rig.runDir, callId)).length,
    };
    record.line5 = line5;
    save();

    // Line 6: each view held for `minutes`, the memory read at its end with nothing of DevTools attached.
    const line6: Record<string, unknown>[] = [];
    for (const view of views) {
      if (view === 'grid') await setLayout(shell, 'grid');
      if (view === 'speaker') await setLayout(shell, 'speaker');
      if (view === 'share') await startShare();
      if (view === 'small') {
        await windowOf(shell)
          .getByRole('button', { name: shell.t.callRoom('minimise'), exact: true })
          .click();
        await shell.page.locator('[data-call-window="minimised"]').waitFor({ timeout: STEP_MS });
      }
      const before = await onlyShown(rig, callId, evalShell, everyone);
      ctx.log(`view ${view}: held for ${String(minutes)} min: ${JSON.stringify(before)}`);
      // Playwright off the shell's page for the hold (M4 read memory with no DevTools client attached).
      await shell.browser?.close();
      const startedAt = Date.now();
      await sleep(minutes * 60_000);
      const memory = await memoryOf(shellPid, data);
      const heldMinutes = Math.round((Date.now() - startedAt) / 600) / 100;
      const { browser: b2, context: c2, page: p2 } = await attach(shell.port ?? 0, rig.nodeUrl);
      shell = { ...shell, browser: b2, context: c2, page: p2 };
      const after = await onlyShown(rig, callId, (e) => p2.evaluate(e), everyone);
      const health = await healthAll(publishers);
      const samples = sampler.samples.filter((s) => s.at >= startedAt);
      line6.push({
        view,
        heldMinutes,
        memory,
        overLimit: (memory.privateWorkingSetMB as number) > LIMIT_MB,
        shownBefore: before,
        shownAfter: after,
        publishers: { ...health, each: undefined },
        publishersEach: health.each,
        machine: {
          samples: samples.length,
          disturbed: disturbed(samples).length,
          othersProcessorsMax: Math.max(0, ...samples.map((s) => s.othersProcessors)),
          oursProcessorsRange: [
            Math.min(...samples.map((s) => s.oursProcessors)),
            Math.max(...samples.map((s) => s.oursProcessors)),
          ],
          availableMBMin: Math.min(...samples.map((s) => s.availableMB)),
        },
      });
      record.line6 = line6;
      save();
      ctx.log(
        `view ${view}: ${String(memory.privateWorkingSetMB)} MB private working set; publishers healthy ${String(health.healthy)}/${String(health.of)}`,
      );
      if (view === 'share') await stopShare();
      if (view === 'small')
        await shell.page
          .getByRole('button', { name: shell.t.callKit('returnToCall'), exact: true })
          .click();
    }

    // Line 5's last control with everyone measured: the host removes one.
    const removed = publishers.at(-1);
    if (removed !== undefined) {
      await hostAction(shell, removed, mt('remove'));
      await shell.page.locator('[data-meeting-remove-confirm]').click();
      await waitUntil(
        'the server holds the removal and the media server let the person go',
        async () => {
          const seat = await seatOf(rig, first, callId, removed.who.userId);
          const gone = !(await liveKitParticipants(rig.runDir, callId)).some(
            (p) => p.identity === removed.who.userId,
          );
          return seat?.state?.includes('REMOVED') === true && gone;
        },
        STEP_MS,
      );
      (record.line5 as Record<string, unknown>).removed = {
        seat: await seatOf(rig, first, callId, removed.who.userId),
        presentAfter: (await liveKitParticipants(rig.runDir, callId)).length,
      };
      await closePeople(shell).catch(() => undefined);
    }
    for (const p of [shell, ...publishers]) p.guard.check();
    save();
    return record;
  } catch (error) {
    record.error = error instanceof Error ? (error.stack ?? error.message) : String(error);
    save();
    throw error;
  } finally {
    await sampler.stop();
    writeFileSync(join(ctx.out, 'machine.json'), JSON.stringify(sampler.samples));
    for (const p of publishers) await p.close();
    for (const b of browsers) await b.close().catch(() => undefined);
    await shell.close();
  }
}
