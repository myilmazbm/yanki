// Exit lines 2 and 3 (docs/m5-plan.md 1.3 and section 6): 1:1 calls in a row between two people, each a full cycle
// (ring, accept, media both ways, hang up, nothing left on the server or in the media server), with the set-up times
// of every call read from the two pages' own statistics (probe.ts). One error ends the run with its cause.
import { appendFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { startDirectChat } from '../../../web/e2e/flows/chat.ts';
import { readState } from '../../../web/e2e/rig/run-state.ts';
import { sql } from '../../../web/e2e/rig/server.ts';
import type { CallRig } from '../callrig.ts';
import { expect, Failure, waitUntil } from '../lib.ts';
import { liveKitParticipants } from './livekit.ts';
import { disturbed, machineSampler, rigRoots } from './machine.ts';
import type { MachineSample } from './machine.ts';
import type { Party } from './parties.ts';
import { decodedBoth, FROZEN_MS, percentiles, PROBE, setupOf } from './probe.ts';
import type { ProbeRead, SetupTimes, StreamStats } from './probe.ts';

/** A step of a call that does not come in this long fails the cycle (a real failure, not a slow one). */
const STEP_MS = 30_000;
/**
 * Knobs for a diagnostic trial, never for the record (README, the valid run): MEASURE_HANGUP `caller` | `callee` (one
 * side ends every call instead of taking turns), MEASURE_MEDIA_SECONDS (a shorter media window), MEASURE_DEVICE_LOG=1
 * (both pages' device events after every cycle, `devices.jsonl`), MEASURE_CALLEE_CAMERA_AT (ms after the accept: the
 * callee turns its camera on then instead of at once, and the picture it receives is watched for a freeze from that
 * moment, `lateCamera`).
 */
const TRIAL = {
  hangUp: ((v) => (v === 'caller' || v === 'callee' ? v : undefined))(process.env.MEASURE_HANGUP),
  mediaSeconds: Number(process.env.MEASURE_MEDIA_SECONDS ?? '5'),
  deviceLog: process.env.MEASURE_DEVICE_LOG === '1',
  calleeCameraAt: ((v) => (v === undefined ? undefined : Number(v)))(
    process.env.MEASURE_CALLEE_CAMERA_AT,
  ),
} as const;
/** Media both ways is checked over this many one-second windows (line 3: at least five seconds). */
const MEDIA_SECONDS = TRIAL.mediaSeconds;

const callWindow = (side: Party, other: Party) =>
  side.page.getByRole('region', {
    name: side.t.callRoom('windowLabel', { name: other.who.displayName }),
  });

const callButton = (side: Party) =>
  side.page.getByRole('button', { name: side.t.calls('startCall'), exact: true });

const probe = <T>(side: Party, expression: string) => side.page.evaluate<T>(expression);

/** The conversation open on `side` with its call button there (opened only when not already). */
export async function openChat(side: Party, rig: CallRig, conversationId: string): Promise<void> {
  if (!side.page.url().endsWith(`/chat/${conversationId}`))
    await side.page.goto(`${rig.nodeUrl}/chat/${conversationId}`);
  await callButton(side).waitFor({ timeout: STEP_MS });
}

/** A direct conversation between the two (made by `a` in the page, as a person makes it). */
export async function conversation(a: Party, b: Party): Promise<string> {
  return startDirectChat(a.page, a.t, b.who.displayName);
}

async function cameraOn(side: Party, other: Party): Promise<void> {
  const window = callWindow(side, other);
  await window.waitFor({ timeout: STEP_MS });
  const camera = window.getByRole('button', { name: side.t.callKit('camera'), exact: true });
  await waitUntil(
    `${side.label}: the camera button`,
    async () => (await camera.getAttribute('aria-pressed')) !== null,
    STEP_MS,
  );
  // A control whose device is opening says so ("Opening", aria-disabled) and ignores presses by design
  // (ui/call/CallControls.tsx): pressed only when it takes presses, as a person waits for the spinner.
  await waitUntil(
    `${side.label}: the camera button takes presses`,
    async () => (await camera.getAttribute('aria-disabled')) !== 'true',
    STEP_MS,
  );
  if ((await camera.getAttribute('aria-pressed')) === 'false') await camera.click();
  await waitUntil(
    `${side.label}: the camera is on`,
    async () => (await camera.getAttribute('aria-pressed')) === 'true',
    STEP_MS,
  );
}

/**
 * What a page shows of its call when a cycle failed: its address (path only), the call windows and their state lines,
 * the control buttons' states, what it sends and receives. No console line (a media socket's address carries its
 * token), no name beyond the seeded ones; the page's last device events (probe.ts `DEVICE_LOG`).
 */
export async function diagnose(side: Party): Promise<Record<string, unknown>> {
  try {
    const page = await side.page.evaluate(() => {
      const windows = [...document.querySelectorAll('[data-call-window]')].map((w) => ({
        kind: w.getAttribute('data-call-window'),
        status: [
          ...w.querySelectorAll('[role="status"], [data-call-problem], [data-call-dropped]'),
        ].map((e) => e.textContent.trim()),
        buttons: [...w.querySelectorAll('button[aria-pressed], button[aria-disabled]')].map(
          (b) => ({
            label: b.getAttribute('aria-label') ?? b.textContent.trim(),
            pressed: b.getAttribute('aria-pressed'),
            disabled: b.getAttribute('aria-disabled') ?? (b as HTMLButtonElement).disabled,
          }),
        ),
      }));
      return {
        path: location.pathname,
        visibility: document.visibilityState,
        ring: document.querySelector('[data-incoming-call]') !== null,
        windows,
      };
    });
    const streams = await probe<StreamStats>(side, PROBE.streams);
    return {
      side: side.label,
      ...page,
      probe: await probe<ProbeRead | null>(side, PROBE.read),
      sending: streams.outbound.map((o) => ({
        kind: o.kind,
        rid: o.rid,
        frames: o.frames,
        packets: o.packets,
      })),
      receiving: streams.inbound.map((i) => ({
        kind: i.kind,
        frames: i.frames,
        samples: i.samples,
      })),
      devices: await probe<unknown[]>(side, PROBE.devices),
    };
  } catch (error) {
    return { side: side.label, error: String(error) };
  }
}

/** The callee answers: in the page's ring box, or (the shell, its ring its own) by Windows' press on Answer. */
async function answer(
  callee: Party,
  caller: Party,
  callId: string,
): Promise<{ ringShownAt?: number; ringOwner: string }> {
  if (callee.shell !== undefined) {
    const decided = await callee.shell.waitFor('ring.decided', (e) => e.callId === callId, STEP_MS);
    if (decided.owner === 'shell') {
      const raised = await callee.shell.waitFor('seam.ring', (e) => e.tag === callId, STEP_MS);
      await callee.shell.second(['--test-toast-activate', `call=${callId}&action=answer`]);
      await callee.shell.waitFor(
        'ring.action',
        (e) => e.callId === callId && e.action === 'answer',
        STEP_MS,
      );
      return { ringShownAt: raised.t, ringOwner: 'shell' };
    }
  }
  const ring = callee.page.getByRole('dialog', { name: caller.who.displayName });
  await ring.waitFor({ timeout: STEP_MS });
  await ring.getByRole('button', { name: callee.t.callKit('answer'), exact: true }).click();
  return { ringOwner: 'page' };
}

interface Delta {
  readonly videoFrames: number;
  readonly audioSamples: number;
}

function received(a: StreamStats, b: StreamStats): Delta {
  const sum = (s: StreamStats, kind: 'audio' | 'video', key: 'frames' | 'samples') =>
    s.inbound.filter((x) => x.kind === kind).reduce((n, x) => n + x[key], 0);
  return {
    videoFrames: sum(b, 'video', 'frames') - sum(a, 'video', 'frames'),
    audioSamples: sum(b, 'audio', 'samples') - sum(a, 'audio', 'samples'),
  };
}

/** The media phase gives up when MEDIA_SECONDS good seconds in a row did not come within this many seconds. */
const MEDIA_LIMIT_SECONDS = 20;

/**
 * Media both ways for MEDIA_SECONDS seconds in a row: in every one-second window both sides decoded video frames and
 * audio samples from the other. Seconds before the run of good ones (a picture that stalls right after the first frame,
 * for instance while the received layer changes) are kept and counted, not hidden; no run within MEDIA_LIMIT_SECONDS
 * fails the cycle.
 */
async function mediaBothWays(
  a: Party,
  b: Party,
): Promise<{ a: Delta[]; b: Delta[]; secondsBeforeGoodRun: number }> {
  const out = { a: [] as Delta[], b: [] as Delta[] };
  let [pa, pb] = await Promise.all([
    probe<StreamStats>(a, PROBE.streams),
    probe<StreamStats>(b, PROBE.streams),
  ]);
  let good = 0;
  for (let i = 0; good < MEDIA_SECONDS; i++) {
    expect(
      i < MEDIA_LIMIT_SECONDS,
      `no ${String(MEDIA_SECONDS)} s of media both ways within ${String(MEDIA_LIMIT_SECONDS)} s: ${JSON.stringify(out)}`,
    );
    await sleep(1000);
    const [na, nb] = await Promise.all([
      probe<StreamStats>(a, PROBE.streams),
      probe<StreamStats>(b, PROBE.streams),
    ]);
    const da = received(pa, na);
    const db = received(pb, nb);
    out.a.push(da);
    out.b.push(db);
    const ok = (d: Delta) => d.videoFrames > 0 && d.audioSamples > 0;
    good = ok(da) && ok(db) ? good + 1 : 0;
    pa = na;
    pb = nb;
  }
  return { ...out, secondsBeforeGoodRun: out.a.length - MEDIA_SECONDS };
}

/** What the media server holds for `room` (a call's id): whether the room is listed, and its participants. */
async function liveKitHolds(
  rig: CallRig,
  room: string,
): Promise<{ room: boolean; participants: number }> {
  const [rooms, participants] = await Promise.all([
    rig.rooms(),
    liveKitParticipants(rig.runDir, room),
  ]);
  return { room: rooms.includes(room), participants: participants.length };
}

export interface CycleRecord {
  readonly cycle: number;
  readonly callId: string;
  readonly caller: string;
  readonly callee: string;
  readonly ringOwner: string;
  readonly setup: SetupTimes;
  readonly reads: { readonly caller: ProbeRead; readonly callee: ProbeRead };
  readonly media: { a: Delta[]; b: Delta[]; secondsBeforeGoodRun: number };
  /** Each side's longest stretch without a new picture frame after its first (probe.ts `frozen`). */
  readonly frozen: { readonly caller: number | null; readonly callee: number | null };
  /** Trial MEASURE_CALLEE_CAMERA_AT: the callee's received picture over FROZEN_WINDOW_MS from its late camera press. */
  readonly lateCamera?: { readonly frozen: number; readonly done: boolean; readonly from: number };
  readonly hungUpBy: string;
  /** Hang-up press to: both windows gone, the server's call ended, no open call, no room in the media server. */
  readonly endMs: { windows: number; server: number; mediaServer: number };
  readonly startedAt: string;
}

/** Calls still open in the node's database (ringing or live), whoever's. */
async function openCalls(rig: CallRig): Promise<number> {
  const instance = readState(rig.runDir)?.instance;
  if (instance === undefined) throw new Failure('the run has no LocalDB instance');
  const out = await sql(
    instance,
    'yanki_web_e2e_media',
    'SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.calls WHERE state < 2;',
  );
  const n = Number(out.trim().split(/\s+/).at(-1));
  if (!Number.isFinite(n)) throw new Failure(`open calls: ${out}`);
  return n;
}

/** One full cycle: `caller` calls, `callee` answers, media both ways, `hangsUp` ends it, nothing is left. */
export async function cycle(
  rig: CallRig,
  caller: Party,
  callee: Party,
  conversationId: string,
  index: number,
  hangsUp: 'caller' | 'callee',
): Promise<CycleRecord> {
  const startedAt = new Date().toISOString();
  await Promise.all([openChat(caller, rig, conversationId), openChat(callee, rig, conversationId)]);
  await Promise.all([probe(callee, PROBE.arm), probe(caller, PROBE.arm)]);
  const started = caller.page.waitForResponse(
    (r) =>
      r.request().method() === 'POST' &&
      new URL(r.url()).pathname === `/api/v1/conversations/${conversationId}/calls`,
    { timeout: STEP_MS },
  );
  await callButton(caller).click();
  const response = await started;
  expect(response.status() < 300, `starting the call: ${String(response.status())}`);
  const callId = ((await response.json()) as { call: { id: string } }).call.id;
  // The caller's camera goes on while it rings (the ringing call joins with it off, P40 c), so the callee has the
  // caller's picture to decode from its accept on.
  await cameraOn(caller, callee);
  await waitUntil(
    `${caller.label}: its camera is sent`,
    async () =>
      (await probe<StreamStats>(caller, PROBE.streams)).outbound.some(
        (s) => s.kind === 'video' && s.frames > 0,
      ),
    STEP_MS,
  );
  const answered = await answer(callee, caller, callId);
  // The callee joins with its camera off too: the rig turns it on at once (the press is timed: `calleeCamera`).
  let lateCamera: { readonly pressedAt: number; readonly watchFrom: number } | undefined;
  if (TRIAL.calleeCameraAt === undefined) await cameraOn(callee, caller);
  else {
    // Trial: the callee first decodes the caller's picture, then turns its camera on at the given moment while the
    // picture it receives is watched.
    await waitUntil(
      `${callee.label}: the caller's picture`,
      async () => decodedBoth(await probe<ProbeRead | null>(callee, PROBE.read)),
      STEP_MS,
    );
    const accept = (await probe<ProbeRead>(callee, PROBE.read)).accept ?? 0;
    const wait =
      accept +
      TRIAL.calleeCameraAt -
      (await probe<number>(callee, 'performance.timeOrigin + performance.now()'));
    if (wait > 0) await sleep(wait);
    const watchFrom = await probe<number>(callee, PROBE.watch);
    await cameraOn(callee, caller);
    lateCamera = { pressedAt: Date.now(), watchFrom };
  }
  await waitUntil(
    'both sides decoded sound and picture',
    async () =>
      decodedBoth(await probe<ProbeRead | null>(caller, PROBE.read)) &&
      decodedBoth(await probe<ProbeRead | null>(callee, PROBE.read)),
    STEP_MS,
  );
  const reads = {
    caller: await probe<ProbeRead>(caller, PROBE.read),
    callee: await probe<ProbeRead>(callee, PROBE.read),
  };
  const setup = setupOf(reads.caller, reads.callee, {
    ...(answered.ringShownAt === undefined ? {} : { ringShownAt: answered.ringShownAt }),
  });
  if (setup === null) throw new Failure(`no set-up time: ${JSON.stringify(reads)}`);
  const media = await mediaBothWays(caller, callee);
  const late =
    lateCamera === undefined
      ? undefined
      : await probe<{ frozen: number; done: boolean; from: number } | null>(callee, PROBE.watched);
  // The media window outlasts the probe's FROZEN_WINDOW_MS: `frozen` is final now.
  const frozen = {
    caller: (await probe<ProbeRead>(caller, PROBE.read)).frozen,
    callee: (await probe<ProbeRead>(callee, PROBE.read)).frozen,
  };

  const [leaver, stays] = hangsUp === 'caller' ? [caller, callee] : [callee, caller];
  const pressed = Date.now();
  await callWindow(leaver, stays)
    .getByRole('button', { name: leaver.t.callKit('leave'), exact: true })
    .click();
  await Promise.all([
    callWindow(leaver, stays).waitFor({ state: 'hidden', timeout: STEP_MS }),
    callWindow(stays, leaver).waitFor({ state: 'hidden', timeout: STEP_MS }),
  ]);
  const windows = Date.now() - pressed;
  await waitUntil(
    'the server holds the call ended and nothing open',
    async () => {
      const r = await rig.api(caller.who.ordinal, `/api/v1/calls/${callId}`);
      const call = (r.body as { call?: { state?: string; outcome?: string } }).call;
      if (call?.state !== 'CALL_STATE_ENDED') return false;
      expect(call.outcome === 'CALL_OUTCOME_COMPLETED', `the call ended ${String(call.outcome)}`);
      for (const side of [caller, callee]) {
        const list = await rig.api(side.who.ordinal, '/api/v1/calls');
        if ((list.body as { calls?: unknown[] }).calls?.length !== 0) return false;
      }
      return (await openCalls(rig)) === 0;
    },
    STEP_MS,
  );
  const server = Date.now() - pressed;
  await waitUntil(
    'the media server holds no room and no participant',
    async () => {
      const held = await liveKitHolds(rig, callId);
      return !held.room && held.participants === 0;
    },
    STEP_MS,
  );
  const mediaServer = Date.now() - pressed;
  for (const side of [caller, callee]) {
    expect(
      (await side.page.locator('[data-incoming-call], [data-call-window]').count()) === 0,
      `${side.label}: a ring or a call window is left`,
    );
    await probe(side, PROBE.disarm);
  }
  // The shell rings in its own notification, never in the page: a ring it raised is left only if the page never ended
  // it. Answered, the page ends the ring and the shell withdraws the notification (ring.rs `end`); the test build
  // records the withdrawal (seams.rs `RecordedRinger`).
  if (callee.shell !== undefined && answered.ringOwner === 'shell') {
    const shell = callee.shell;
    const withdrawn = shell
      .entries()
      .some((e) => e.kind === 'seam.ring-withdraw' && e.tag === callId);
    expect(withdrawn, `${callee.label}: the ring's notification of ${callId} was not withdrawn`);
  }
  return {
    cycle: index,
    callId,
    caller: caller.label,
    callee: callee.label,
    ringOwner: answered.ringOwner,
    setup,
    reads,
    media,
    frozen,
    ...(late === undefined || late === null ? {} : { lateCamera: late }),
    hungUpBy: leaver.label,
    endMs: { windows, server, mediaServer },
    startedAt,
  };
}

export interface RunOptions {
  readonly cycles: number;
  /** Who calls in cycle `i` (0-based). */
  readonly direction: (i: number) => 'a-calls' | 'b-calls';
  readonly out: string;
  log(line: string): void;
}

/**
 * Runs `cycles` full cycles between `a` and `b`, writing every cycle to `cycles.jsonl` in `out` as it ends; stops at
 * the first error (the record of the run carries it). The summary leaves the first five calls of each direction out.
 */
export async function runCycles(
  rig: CallRig,
  a: Party,
  b: Party,
  options: RunOptions,
): Promise<Record<string, unknown>> {
  const conversationId = await conversation(a, b);
  const file = join(options.out, 'cycles.jsonl');
  writeFileSync(file, '');
  if (TRIAL.deviceLog) writeFileSync(join(options.out, 'devices.jsonl'), '');
  const sampler = machineSampler(rigRoots(rig.runDir));
  const records: CycleRecord[] = [];
  let error: string | null = null;
  const began = Date.now();
  try {
    for (let i = 0; i < options.cycles; i++) {
      const [caller, callee] = options.direction(i) === 'a-calls' ? [a, b] : [b, a];
      try {
        const r = await cycle(
          rig,
          caller,
          callee,
          conversationId,
          i + 1,
          TRIAL.hangUp ?? (i % 2 === 0 ? 'caller' : 'callee'),
        );
        records.push(r);
        appendFileSync(file, `${JSON.stringify(r)}\n`);
        if (TRIAL.deviceLog)
          appendFileSync(
            join(options.out, 'devices.jsonl'),
            `${JSON.stringify({ cycle: i + 1, caller: await probe(caller, PROBE.devices), callee: await probe(callee, PROBE.devices) })}\n`,
          );
        options.log(
          `cycle ${String(i + 1)}: ${caller.label} -> ${callee.label}: audio ${String(r.setup.audio.both)} ms, video ${String(r.setup.video.both)} ms, ring ${String(r.setup.ring)} ms, clean ${String(r.endMs.mediaServer)} ms, stall ${String(r.media.secondsBeforeGoodRun)} s`,
        );
      } catch (e) {
        error = `cycle ${String(i + 1)} (${caller.label} calls ${callee.label}): ${e instanceof Error ? (e.stack ?? e.message) : String(e)}`;
        const seen = [await diagnose(caller), await diagnose(callee)];
        appendFileSync(file, `${JSON.stringify({ cycle: i + 1, error, seen })}\n`);
        break;
      }
    }
    for (const side of [a, b]) side.guard.check();
  } finally {
    await sampler.stop();
    writeFileSync(join(options.out, 'machine.json'), JSON.stringify(sampler.samples));
  }
  const summary = summarise(records, sampler.samples);
  const result = {
    cyclesAsked: options.cycles,
    cyclesDone: records.length,
    error,
    minutes: Math.round((Date.now() - began) / 600) / 100,
    summary,
  };
  writeFileSync(join(options.out, 'summary.json'), JSON.stringify(result, null, 2));
  if (error !== null) throw new Failure(error);
  return result;
}

/** How many calls' picture froze after its first frame (FROZEN_MS), and the longest stretch's p50 / p95 / worst. */
function frozenOf(values: readonly (number | null)[]): Record<string, unknown> {
  const ms = values.flatMap((v) => (v === null ? [] : [Math.round(v)]));
  return { calls: ms.filter((v) => v >= FROZEN_MS).length, ms: percentiles(ms) };
}

/** A counted call is near a disturbed machine sample when one lies within this of its accept (README, the valid run). */
const NEAR_MS = 10_000;
/** A run with more than this share of its counted calls near a disturbed sample is repeated. */
const DISTURBED_SHARE = 0.05;

/**
 * Per direction (caller -> callee): the calls after the first five, and their p50 / p95 / worst; how many of them were
 * near a disturbed machine sample, and whether the run stands by the README's rule.
 */
export function summarise(
  records: readonly CycleRecord[],
  samples: readonly MachineSample[],
): Record<string, unknown> {
  const bad = disturbed(samples);
  const byDirection = new Map<string, CycleRecord[]>();
  for (const r of records) {
    const key = `${r.caller} -> ${r.callee}`;
    byDirection.set(key, [...(byDirection.get(key) ?? []), r]);
  }
  const out: Record<string, unknown> = {};
  for (const [key, list] of byDirection) {
    const counted = list.slice(5);
    out[key] = {
      calls: list.length,
      counted: counted.length,
      soundAndPicture: percentiles(
        counted.map((r) => Math.max(r.setup.audio.both, r.setup.video.both)),
      ),
      audioBoth: percentiles(counted.map((r) => r.setup.audio.both)),
      videoBoth: percentiles(counted.map((r) => r.setup.video.both)),
      audioAtCaller: percentiles(counted.map((r) => r.setup.audio.caller)),
      audioAtCallee: percentiles(counted.map((r) => r.setup.audio.callee)),
      videoAtCaller: percentiles(counted.map((r) => r.setup.video.caller)),
      videoAtCallee: percentiles(counted.map((r) => r.setup.video.callee)),
      calleeCamera: percentiles(
        counted.flatMap((r) => (r.setup.calleeCamera === null ? [] : [r.setup.calleeCamera])),
      ),
      ring: percentiles(counted.flatMap((r) => (r.setup.ring === null ? [] : [r.setup.ring]))),
      maxReadGap: Math.max(...counted.map((r) => r.setup.maxReadGap)),
      cleanMs: percentiles(counted.map((r) => r.endMs.mediaServer)),
      callsWithMediaStall: list.filter((r) => r.media.secondsBeforeGoodRun > 0).length,
      // Every call, the first five too: a picture that stood still for FROZEN_MS or more after its first frame.
      pictureFrozenAtCallee: frozenOf(list.map((r) => r.frozen.callee)),
      pictureFrozenAtCaller: frozenOf(list.map((r) => r.frozen.caller)),
      ...(list.some((r) => r.lateCamera !== undefined)
        ? { lateCameraFrozenAtCallee: frozenOf(list.map((r) => r.lateCamera?.frozen ?? null)) }
        : {}),
      disturbedCalls: counted.filter((r) =>
        bad.some((m) => Math.abs(m.at - (r.reads.callee.accept ?? 0)) <= NEAR_MS),
      ).length,
    };
  }
  const near = Object.values(out).reduce<number>(
    (n, d) => n + (d as { disturbedCalls: number }).disturbedCalls,
    0,
  );
  const counted = Object.values(out).reduce<number>(
    (n, d) => n + (d as { counted: number }).counted,
    0,
  );
  return {
    ...out,
    machine: {
      samples: samples.length,
      disturbed: bad.length,
      othersProcessorsMax: Math.max(0, ...samples.map((m) => m.othersProcessors)),
      oursProcessorsMax: Math.max(0, ...samples.map((m) => m.oursProcessors)),
      valid: counted > 0 && near <= DISTURBED_SHARE * counted,
    },
  };
}
