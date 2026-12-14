// Who rings on this device (features/calls/ring/conductor.ts, docs/m5-plan.md K8, T13, T14 (a), P13,
// P16, P26), against the calls entry's fake: the ring starts and ends by the entry's word only; the
// shell is asked once per ring and obeyed; the page's sound, notification and title follow; the
// missed call respects the conversation's settings.
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import type { CallProblem } from '@yanki/core/calls';
import { afterEach, describe, expect, test, vi } from 'vitest';
import type {
  DesktopCallEvent,
  DesktopRingAnswer,
  DesktopRingEndReason,
  DesktopRingRequest,
} from '../../src/platform/desktopCall.ts';
import { RingConductor } from '../../src/features/calls/ring/conductor.ts';
import type { RingNames, RingTexts } from '../../src/features/calls/ring/conductor.ts';
import type { Notice } from '../../src/features/calls/ring/notices.ts';

const CALLER = '0193a2b4-0000-7000-8000-0000000000a1';
const DM = '0193a2b4-0000-7000-8000-0000000000c1';
const CALL = '0193a2b4-0000-7000-8000-0000000000e1';
const SECOND = '0193a2b4-0000-7000-8000-0000000000e2';

const texts: RingTexts = {
  shell: (names: RingNames) => ({
    title: `${names.caller ?? '?'} calling`,
    body: 'Audio call',
    answer: 'Answer',
    decline: 'Decline',
  }),
  ringNotice: (names) => ({ title: `${names.caller ?? '?'} calling`, body: 'Audio call' }),
  missedNotice: (names) => ({ title: 'Missed call', body: names.caller ?? '?' }),
  title: (names) => `${names?.caller ?? '?'} calling`,
  answeredElsewhere: 'Answered elsewhere',
  problem: (problem: CallProblem, action) => `${action}:${problem}`,
};

interface Rig {
  readonly calls: FakeCallsClient;
  readonly conductor: RingConductor;
  readonly asked: DesktopRingRequest[];
  readonly ended: { callId: string; reason: DesktopRingEndReason }[];
  readonly shown: (Notice & { closed: boolean })[];
  readonly titles: (string | null)[];
  readonly announced: string[];
  readonly tone: { playing: boolean; starts: number };
  /** Sends a shell event (the person pressed, Windows dismissed, …). */
  shellSays(event: DesktopCallEvent): void;
  /** The person sees the page or not. */
  see(seen: boolean): void;
  /** The shell's answer to every `desktopRing` from now on. */
  owner: DesktopRingAnswer['owner'];
  settings: { muted: boolean; notifyLevel: string } | undefined;
}

function rig(options: { seen?: boolean; owner?: DesktopRingAnswer['owner'] } = {}): Rig {
  const calls = createFakeCallsClient();
  let seen = options.seen ?? false;
  const seenListeners = new Set<() => void>();
  const shellListeners = new Set<(event: DesktopCallEvent) => void>();
  const r: Omit<Rig, 'conductor'> & { conductor?: RingConductor } = {
    calls,
    asked: [],
    ended: [],
    shown: [],
    titles: [],
    announced: [],
    tone: { playing: false, starts: 0 },
    owner: options.owner ?? 'page',
    settings: undefined,
    shellSays: (event) => {
      for (const listener of shellListeners) listener(event);
    },
    see: (next) => {
      seen = next;
      for (const listener of seenListeners) listener();
    },
  };
  const conductor = new RingConductor({
    calls,
    shell: {
      ring: (request) => {
        r.asked.push(request);
        return Promise.resolve({
          owner: r.owner,
          reason: r.owner === 'shell' ? 'raised' : 'active',
        });
      },
      end: (callId, reason) => {
        r.ended.push({ callId, reason });
      },
      events: (listener) => {
        shellListeners.add(listener);
        return () => shellListeners.delete(listener);
      },
    },
    tone: {
      start: () => {
        if (!r.tone.playing) r.tone.starts += 1;
        r.tone.playing = true;
      },
      stop: () => {
        r.tone.playing = false;
      },
    },
    show: (notice) => {
      const entry = { ...notice, closed: false };
      r.shown.push(entry);
      return Promise.resolve({
        close: () => {
          entry.closed = true;
        },
      });
    },
    seen: () => seen,
    onSeenChange: (listener) => {
      seenListeners.add(listener);
      return () => seenListeners.delete(listener);
    },
    names: () => Promise.resolve({ caller: 'Ayşe', conversation: undefined }),
    conversation: () => r.settings,
    texts: () => texts,
    title: {
      set: (text) => {
        if (r.titles.at(-1) !== text) r.titles.push(text);
      },
    },
    announce: (text) => {
      r.announced.push(text);
    },
    focusPage: () => undefined,
    openConversation: () => undefined,
    onAnswered: () => undefined,
  });
  conductor.start();
  return Object.assign(r, { conductor });
}

/** Lets the conductor's promises (names, the shell's answer, a notification) settle. */
async function settle(): Promise<void> {
  for (let i = 0; i < 5; i += 1) await Promise.resolve();
}

afterEach(() => {
  vi.useRealTimers();
});

describe('the ring and the entry', () => {
  test('rings from the entry and stops only by its word: no timer of its own', async () => {
    vi.useFakeTimers();
    const r = rig();
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    expect(r.tone.playing).toBe(true);
    expect(r.titles.at(-1)).toBe('Ayşe calling');
    // Long past any ring time: still ringing, the entry has not said otherwise.
    vi.advanceTimersByTime(120_000);
    await settle();
    expect(r.tone.playing).toBe(true);
    expect(r.ended).toEqual([]);
    r.calls.stopRinging(CALL, 'deadline');
    expect(r.tone.playing).toBe(false);
    expect(r.titles.at(-1)).toBeNull();
    expect(r.ended).toEqual([{ callId: CALL, reason: 'ended' }]);
  });

  test('two rings ring together and stop one by one; a silent ring (K8) makes no sound', async () => {
    const r = rig();
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    r.calls.ring({ id: SECOND, startedBy: CALLER, silent: true });
    await settle();
    // The silent one asked the shell nothing.
    expect(r.asked.map((a) => a.callId)).toEqual([CALL]);
    expect(r.tone.playing).toBe(true);
    r.calls.stopRinging(CALL, 'cancelled');
    expect(r.tone.playing).toBe(false);
    expect(r.titles.at(-1)).toBe('Ayşe calling');
    // The silent ring's notification has no sound of its own.
    expect(new Map(r.shown.map((s) => [s.tag, s.silent]))).toEqual(
      new Map([
        [CALL, false],
        [SECOND, true],
      ]),
    );
    r.calls.stopRinging(SECOND, 'deadline');
    expect(r.titles.at(-1)).toBeNull();
    expect(r.ended.map((e) => e.callId)).toEqual([CALL, SECOND]);
  });

  test('answered on another device: said briefly, the shell is told, the box goes', async () => {
    vi.useFakeTimers();
    const r = rig();
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    r.calls.stopRinging(CALL, 'answered-elsewhere');
    expect(r.calls.getState().ringing).toEqual([]);
    expect(r.ended).toEqual([{ callId: CALL, reason: 'answered-elsewhere' }]);
    expect(r.conductor.getState().notes.map((n) => n.text)).toEqual(['Answered elsewhere']);
    expect(r.announced).toEqual(['Answered elsewhere']);
    expect(r.shown[0]?.closed).toBe(true);
    vi.advanceTimersByTime(10_000);
    expect(r.conductor.getState().notes).toEqual([]);
  });

  test('a request in flight cannot be repeated; each refusal is said', async () => {
    const r = rig();
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    r.calls.refuseNext('accept', 'full');
    const first = r.conductor.answer(CALL);
    void r.conductor.answer(CALL);
    expect(r.conductor.getState().busy.has(CALL)).toBe(true);
    await first;
    expect(r.calls.requests.filter((q) => q.method === 'accept')).toHaveLength(1);
    expect(r.conductor.getState().notes.map((n) => n.text)).toEqual(['answer:full']);
  });
});

describe('who rings: the desktop shell', () => {
  test('the shell rings: the page makes no sound and raises no notification', async () => {
    const r = rig({ owner: 'shell' });
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    expect(r.asked).toHaveLength(1);
    expect(r.asked[0]).toMatchObject({ callId: CALL, title: 'Ayşe calling', video: false });
    expect(r.tone.starts).toBe(0);
    expect(r.shown).toEqual([]);
    // The box and the title still mark it.
    expect(r.calls.getState().ringing).toHaveLength(1);
    expect(r.titles.at(-1)).toBe('Ayşe calling');
    r.calls.stopRinging(CALL, 'deadline');
    expect(r.ended).toEqual([{ callId: CALL, reason: 'ended' }]);
    expect(r.asked).toHaveLength(1);
  });

  test('"not shown": the page rings from then on (sound and notification)', async () => {
    const r = rig({ owner: 'shell' });
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    r.shellSays({ callId: CALL, action: 'not-shown' });
    await settle();
    expect(r.tone.playing).toBe(true);
    expect(r.shown.map((s) => s.tag)).toEqual([CALL]);
  });

  test("a press on the notification's body: the window comes up and the page rings on", async () => {
    const r = rig({ owner: 'shell' });
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    r.see(true);
    r.shellSays({ callId: CALL, action: 'open' });
    await settle();
    expect(r.tone.playing).toBe(true);
    expect(r.shown).toEqual([]);
    expect(r.calls.requests).toEqual([]);
  });

  test('a notification the person dismissed leaves the ring silent here (P26), the box stays', async () => {
    const r = rig({ owner: 'shell' });
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    r.shellSays({ callId: CALL, action: 'dismissed', reason: 'user' });
    r.see(false);
    await settle();
    expect(r.tone.starts).toBe(0);
    expect(r.shown).toEqual([]);
    expect(r.calls.getState().ringing).toHaveLength(1);
  });

  test("the shell's Answer and Decline act as if pressed here", async () => {
    const r = rig({ owner: 'shell' });
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    r.calls.ring({ id: SECOND, conversationId: DM, startedBy: CALLER });
    await settle();
    r.shellSays({ callId: CALL, action: 'answer' });
    await settle();
    r.shellSays({ callId: SECOND, action: 'decline' });
    await settle();
    expect(r.calls.requests.map((q) => [q.method, q.args[0]])).toEqual([
      ['accept', CALL],
      ['decline', SECOND],
    ]);
    expect(r.ended).toEqual([
      { callId: CALL, reason: 'answered' },
      { callId: SECOND, reason: 'declined' },
    ]);
  });

  test('a shell ring that turns silent (the person joined another call) is ended in the shell', async () => {
    const r = rig({ owner: 'shell' });
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER, silent: true });
    expect(r.ended).toEqual([{ callId: CALL, reason: 'ended' }]);
    expect(r.tone.starts).toBe(0);
  });
});

describe('the page notification', () => {
  test('tagged with the call id while the page is not seen; none while it is', async () => {
    const r = rig({ seen: true });
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    expect(r.shown).toEqual([]);
    // The person turns away while it rings: told now.
    r.see(false);
    await settle();
    expect(r.shown.map((s) => [s.tag, s.title])).toEqual([[CALL, 'Ayşe calling']]);
  });

  test("the missed call: once, by the conversation's mute and level, nothing when seen", async () => {
    const r = rig();
    r.settings = { muted: true, notifyLevel: 'all' };
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    r.calls.stopRinging(CALL, 'deadline');
    await settle();
    // The ring's own notification only: the muted conversation's missed call says nothing.
    expect(r.shown.map((s) => s.title)).toEqual(['Ayşe calling']);

    r.settings = { muted: false, notifyLevel: 'mentions' };
    r.calls.ring({ id: SECOND, conversationId: DM, startedBy: CALLER });
    await settle();
    r.calls.stopRinging(SECOND, 'deadline');
    await settle();
    // It names its conversation: shown through the worker's registration, a click opens it.
    expect(r.shown.at(-1)).toMatchObject({
      tag: SECOND,
      title: 'Missed call',
      silent: true,
      conversationId: DM,
    });

    const seen = rig({ seen: true });
    seen.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    seen.calls.stopRinging(CALL, 'deadline');
    await settle();
    expect(seen.shown).toEqual([]);
  });

  test("a ring ignores the conversation's mute (P16)", async () => {
    const r = rig();
    r.settings = { muted: true, notifyLevel: 'none' };
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    expect(r.tone.playing).toBe(true);
    expect(r.shown.map((s) => s.tag)).toEqual([CALL]);
  });

  test('disposed: every ring ends in the shell, the sound and the mark go', async () => {
    const r = rig({ owner: 'shell' });
    r.calls.ring({ id: CALL, conversationId: DM, startedBy: CALLER });
    await settle();
    r.conductor.dispose();
    expect(r.ended).toEqual([{ callId: CALL, reason: 'ended' }]);
    expect(r.titles.at(-1)).toBeNull();
  });
});
