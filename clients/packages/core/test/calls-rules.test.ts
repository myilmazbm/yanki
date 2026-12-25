import { describe, expect, it } from 'vitest';
import { LOCATE_AFTER_MS, LOCATE_REPEAT_MS } from '../src/calls/index.js';
import { CALL, CALLER, createStub, DM, ME, ringingDto } from './calls/stub.js';
import type { Scripted, Stub } from './calls/stub.js';

/**
 * The client rules of docs/protocol.md "Arama ipucu (T1)" and T6's corrected rule, each where a
 * regression would otherwise go unnoticed. The connection is a stub and the HTTP answers are
 * scripted, so every frame's order is the test's.
 */

const ACTIVE = 2;
const ENDED = 3;
const P_RINGING = 1;
const P_JOINED = 2;
const SEAT = '0190f0a1-0000-7000-8000-00000000f001';

/** The read of CALL after its ring ended unanswered (`GET /api/v1/calls/{id}`). */
const missedDto = (stub: Stub) => ({
  call: {
    ...ringingDto(2, '2026-12-14T10:00:30.000Z'),
    state: 'CALL_STATE_ENDED',
    outcome: 'CALL_OUTCOME_MISSED',
    seat: { state: 'CALL_PARTICIPANT_STATE_MISSED', role: 'participant' },
  },
  serverTime: stub.serverTime,
});

const ringing = (stub: Stub): boolean => stub.calls.getState().ringing.some((c) => c.id === CALL);

/** A device answers: the seat is this device's, the media connected. */
async function inCall(stub: Stub, url = 'wss://n1.corp.example/media/a/rtc'): Promise<string> {
  stub.answer(`POST /api/v1/calls/${CALL}/accept`, (request) => ({
    status: 200,
    json: {
      call: {
        ...ringingDto(2, '2026-12-14T10:00:30.000Z'),
        state: 'CALL_STATE_ACTIVE',
        seat: {
          state: 'CALL_PARTICIPANT_STATE_JOINED',
          role: 'participant',
          requestId: request.body?.requestId,
        },
      },
      media: { url, token: 'media-token' },
      serverTime: stub.serverTime,
    },
  }));
  const result = await stub.calls.accept(CALL);
  expect(result.ok).toBe(true);
  const sent = stub.requests.find((r) => r.path.endsWith('/accept'));
  return String(sent?.body?.requestId);
}

describe('calls: the hint rules', () => {
  it('ignores an older hint, takes a doubled one, and keeps an ended call ended', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 3n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    expect(ringing(stub)).toBe(true);
    // An older hint after a newer one (the call had ended at v2 in some other order): ignored.
    stub.hint({ version: 2n, state: ENDED, outcome: 4, ownState: 5 });
    expect(ringing(stub)).toBe(true);
    // The same hint again (the server's re-announcement, a duplicate): harmless, and it cannot
    // push the ring's end back.
    await stub.advance(10_000);
    stub.hint({ version: 3n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    await stub.advance(19_999);
    expect(ringing(stub)).toBe(true);
    await stub.advance(1);
    expect(ringing(stub)).toBe(false);
    // The call ends; a late copy of its ringing hint cannot bring it back.
    stub.hint({ version: 4n, state: ENDED, outcome: 4, ownState: 5 });
    stub.hint({ version: 3n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    expect(stub.calls.getState().calls).toEqual([]);
  });

  it('a stop the node tells again (P70 b) changes nothing: the same final hint twice', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    const missed: string[] = [];
    stub.calls.on('missed', (call) => missed.push(call.id));
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    // The write's own hint, then the node's stop with the same version: one missed call, nothing
    // comes back; the node's ring of an older version after it is ignored.
    stub.hint({ version: 2n, state: ENDED, outcome: 2, ownState: 5 });
    stub.hint({ version: 2n, state: ENDED, outcome: 2, ownState: 5 });
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 20_000 });
    expect(ringing(stub)).toBe(false);
    expect(missed).toEqual([CALL]);
    expect(stub.calls.getState().calls).toEqual([]);
  });

  it('times the ring from the hint on the monotonic clock, whatever the wall clock says', async () => {
    const stub = createStub({ wallClockOffsetMs: 3_600_000 });
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 20_000 });
    await stub.advance(19_999);
    expect(ringing(stub)).toBe(true);
    await stub.advance(1);
    expect(ringing(stub)).toBe(false);
    // A read's deadline is the server's: ringDeadline − serverTime, counted from its arrival.
    stub.list = [
      ringingDto(5, '2026-12-14T10:00:12.000Z', { id: '0190f0a1-0000-7000-8000-0000000000d2' }),
    ];
    stub.welcome();
    await stub.settle();
    expect(stub.calls.getState().ringing.map((c) => c.id)).toEqual([
      '0190f0a1-0000-7000-8000-0000000000d2',
    ]);
    await stub.advance(11_999);
    expect(stub.calls.getState().ringing).toHaveLength(1);
    await stub.advance(1);
    expect(stub.calls.getState().ringing).toHaveLength(0);
  });

  it('rings by the person’s own row: a group call that went active still rings for the others', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, kind: 2, ownState: P_RINGING, ringRemainingMs: 30_000 });
    // Somebody answered: the conversation hint says ACTIVE and carries no own fields.
    stub.hint({ version: 2n, kind: 2, state: ACTIVE, ringRemainingMs: 29_000 });
    expect(ringing(stub)).toBe(true);
    // My own hint of the same version says ACTIVE with my row still RINGING.
    stub.hint({
      version: 2n,
      kind: 2,
      state: ACTIVE,
      ownState: P_RINGING,
      ringRemainingMs: 29_000,
    });
    expect(ringing(stub)).toBe(true);
    // My ring ran out (MISSED): the call goes on, my ring stops, a missed call is reported once.
    const missed: string[] = [];
    stub.calls.on('missed', (call) => missed.push(call.id));
    stub.hint({ version: 3n, kind: 2, state: ACTIVE, ownState: 5 });
    stub.hint({ version: 3n, kind: 2, state: ACTIVE, ownState: 5 });
    expect(ringing(stub)).toBe(false);
    expect(missed).toEqual([CALL]);
    expect(stub.calls.getState().calls[0]).toMatchObject({
      state: 'active',
      me: 'missed',
      canJoin: true,
    });
  });

  it('an own RINGING without ringRemainingMs means the ring is over, in the same version too', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    expect(ringing(stub)).toBe(true);
    stub.hint({ version: 1n, ownState: P_RINGING });
    expect(ringing(stub)).toBe(false);
    stub.hint({ version: 2n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    expect(ringing(stub)).toBe(true);
    stub.hint({ version: 3n, ownState: P_RINGING });
    expect(ringing(stub)).toBe(false);
  });

  it('a kind of a later level does not ring and is read once', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, kind: 9, ownState: P_RINGING, ringRemainingMs: 30_000 });
    stub.hint({ version: 1n, kind: 9, ownState: P_RINGING, ringRemainingMs: 30_000 });
    await stub.settle();
    expect(ringing(stub)).toBe(false);
    expect(stub.requests.filter((r) => r.path === `/api/v1/calls/${CALL}`)).toHaveLength(1);
  });

  it('a hint naming another request as my seat stops the ring, and takes the call off this device', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    const mine = await inCall(stub);
    expect(stub.port.connects).toHaveLength(1);
    expect(stub.calls.getState().current).toMatchObject({ call: { here: true } });
    // My own hint repeats my seat: nothing changes.
    stub.hint({ version: 2n, state: ACTIVE, ownState: P_JOINED, seatRequestId: mine });
    expect(stub.calls.getState().current?.out).toBeUndefined();
    // Another device took the seat over ("burada sürdür" there).
    stub.hint({ version: 3n, state: ACTIVE, ownState: P_JOINED, seatRequestId: SEAT });
    const state = stub.calls.getState();
    expect(state.current?.out).toBe('elsewhere');
    expect(stub.port.disconnects).toBe(1);
    expect(state.calls[0]).toMatchObject({ here: false, elsewhere: true, canJoin: true });
  });
});

describe('calls: the list read', () => {
  it('reads after every Welcome at once and after ResyncRequired within a second', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    expect(stub.requests.map((r) => `${r.method} ${r.path}`)).toEqual(['GET /api/v1/calls']);
    stub.resync();
    stub.resync();
    await stub.advance(999);
    await stub.advance(1);
    expect(stub.requests.filter((r) => r.path === '/api/v1/calls')).toHaveLength(2);
  });

  it('a reconnect in the middle of a ring gets the ring back, or learns that it ended', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    stub.drop();
    await stub.advance(10_000);
    // Still ringing on the server: the list gives it back with its deadline.
    stub.serverTime = '2026-12-14T10:00:10.000Z';
    stub.list = [ringingDto(1, '2026-12-14T10:00:30.000Z')];
    stub.welcome();
    await stub.settle();
    expect(ringing(stub)).toBe(true);
    // The hint that ended it was lost meanwhile: the next read does not list it, and its outcome
    // is read once, so this device reports the missed call as the others do (P13).
    const missed: string[] = [];
    stub.calls.on('missed', (call) => missed.push(call.id));
    stub.answer(`GET /api/v1/calls/${CALL}`, { status: 200, json: missedDto(stub) });
    stub.drop();
    stub.list = [];
    stub.welcome();
    await stub.settle();
    expect(ringing(stub)).toBe(false);
    expect(stub.calls.getState().calls).toEqual([]);
    expect(missed).toEqual([CALL]);
  });

  it('a ring whose final hint was lost is read once after its end, then shows nothing', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    const missed: string[] = [];
    stub.calls.on('missed', (call) => missed.push(call.id));
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    stub.answer(`GET /api/v1/calls/${CALL}`, { status: 200, json: missedDto(stub) });
    await stub.advance(30_000);
    expect(ringing(stub)).toBe(false);
    await stub.advance(4_999);
    expect(stub.requests.filter((r) => r.path === `/api/v1/calls/${CALL}`)).toHaveLength(0);
    await stub.advance(1);
    expect(stub.requests.filter((r) => r.path === `/api/v1/calls/${CALL}`)).toHaveLength(1);
    expect(stub.calls.getState().calls).toEqual([]);
    expect(missed).toEqual([CALL]);
    expect(stub.clock.pending).toBe(0);
  });

  it('keeps a call first seen by a hint while the read flies', async () => {
    const stub = createStub();
    stub.answer('GET /api/v1/calls', {
      status: 200,
      json: { calls: [], serverTime: stub.serverTime },
    });
    stub.welcome();
    // The read is in flight (its answer is a microtask away); a hint arrives first.
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    await stub.settle();
    expect(ringing(stub)).toBe(true);
  });

  it('an entry created after the connection opened reads at once', async () => {
    const stub = createStub({ openWith: { level: 5, callsEnabled: true } });
    stub.list = [ringingDto(1, '2026-12-14T10:00:30.000Z')];
    await stub.settle();
    expect(stub.requests.map((r) => r.path)).toEqual(['/api/v1/calls']);
  });

  it('a level-4 node gets no call request, and its hints ring nothing', async () => {
    const stub = createStub();
    stub.welcome(4, true);
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    await stub.settle();
    expect(await stub.calls.start(DM, 'ring')).toEqual({ ok: false, problem: 'unavailable' });
    expect(await stub.calls.accept(CALL)).toEqual({ ok: false, problem: 'unavailable' });
    stub.welcome(5, false);
    await stub.settle();
    expect(stub.requests).toEqual([]);
    expect(stub.calls.getState()).toMatchObject({ available: false, ringing: [] });
  });
});

describe('calls: requests', () => {
  it('repeats an accept whose answer was lost with the same request id', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    stub.answer(`POST /api/v1/calls/${CALL}/accept`, 'drop', 'drop', 'drop');
    const lost = stub.calls.accept(CALL);
    for (let i = 0; i < 12; i += 1) await stub.advance(250);
    expect(await lost).toEqual({ ok: false, problem: 'network' });
    await inCall(stub);
    const ids = stub.requests
      .filter((r) => r.path.endsWith('/accept'))
      .map((r) => r.body?.requestId);
    expect(ids).toHaveLength(4);
    expect(new Set(ids).size).toBe(1);
  });

  it('turns every refusal into a state, and stops the ring', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    const cases: [number, string, string][] = [
      [409, 'call_ended', 'ended'],
      [409, 'seat_moved', 'answered-elsewhere'],
      [403, 'call_removed', 'removed'],
      [422, 'call_full', 'full'],
      [503, 'media_unavailable', 'media-unavailable'],
      [429, 'rate_limited', 'rate-limited'],
    ];
    for (const [i, [status, code, problem]] of cases.entries()) {
      const id = `0190f0a1-0000-7000-8000-0000000001${i.toString().padStart(2, '0')}`;
      stub.hint({ callId: id, version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
      stub.answer(`POST /api/v1/calls/${id}/accept`, { status, json: { status, code } });
      expect(await stub.calls.accept(id)).toEqual({ ok: false, problem });
      // Only a refusal the person may simply repeat keeps the ring.
      expect(stub.calls.getState().ringing.some((c) => c.id === id)).toBe(
        problem === 'rate-limited',
      );
    }
    // A 503 media_unavailable is not retried by itself.
    expect(stub.requests.filter((r) => r.path.endsWith('/accept'))).toHaveLength(cases.length);
  });

  it('declining stops this device at once', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    const pending = stub.calls.decline(CALL);
    expect(ringing(stub)).toBe(false);
    await pending;
    expect(stub.requests.at(-1)).toMatchObject({
      method: 'POST',
      path: `/api/v1/calls/${CALL}/decline`,
    });
  });
});

describe('calls: where is my call (T6)', () => {
  const locate = `POST /api/v1/calls/${CALL}/locate`;
  const at =
    (url: string): Scripted =>
    (request) => ({
      status: 200,
      json: {
        call: {
          ...ringingDto(3, '2026-12-14T10:00:30.000Z'),
          state: 'CALL_STATE_ACTIVE',
          seat: {
            state: 'CALL_PARTICIPANT_STATE_JOINED',
            role: 'participant',
            requestId: request.body?.requestId,
          },
        },
        media: { url, token: 'media-token' },
        serverTime: '2026-12-14T10:00:05.000Z',
      },
    });
  const locates = (stub: Stub): number =>
    stub.requests.filter((r) => r.path.endsWith('/locate')).length;

  async function connected(): Promise<Stub> {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    await inCall(stub, 'wss://n1.corp.example/media/a/rtc');
    return stub;
  }

  it('a node that stays dead: asks after 2 s, again every few seconds, connects where the room moved', async () => {
    const stub = await connected();
    stub.answer(
      locate,
      at('wss://n1.corp.example/media/a/rtc'),
      at('wss://n1.corp.example/media/b/rtc'),
    );
    stub.calls.mediaSignal('lost'); // the library's signal dropped (~0.1 s after the node died)
    await stub.advance(LOCATE_AFTER_MS - 1);
    expect(locates(stub)).toBe(0);
    await stub.advance(1);
    expect(locates(stub)).toBe(1); // the same place: wait (the server's probe has not decided yet)
    expect(stub.port.connects).toHaveLength(1);
    await stub.advance(LOCATE_REPEAT_MS);
    expect(locates(stub)).toBe(2); // moved: connect there with the new token
    expect(stub.port.connects).toEqual([
      'wss://n1.corp.example/media/a/rtc',
      'wss://n1.corp.example/media/b/rtc',
    ]);
    // The new connection owes no 'back': handing over the pair ends the locating.
    expect(stub.calls.getState().current?.locating).toBe(false);
    await stub.advance(60_000);
    expect(locates(stub)).toBe(2);
    // The same seat throughout: every locate carried this device's request id.
    const ids = new Set(
      stub.requests.filter((r) => r.path.endsWith('/locate')).map((r) => r.body?.requestId),
    );
    expect(ids.size).toBe(1);
  });

  it('a node or proxy that restarts while media flows: a short drop asks nothing, a long one only waits', async () => {
    const stub = await connected();
    stub.calls.mediaSignal('lost');
    await stub.advance(1_500); // the node came back (reconnected at 1.2–1.8 s)
    stub.calls.mediaSignal('back');
    await stub.advance(30_000);
    expect(locates(stub)).toBe(0);
    // The api node (the proxy) restarts: the signal is back only after 7–9 s; media flows.
    stub.answer(
      locate,
      at('wss://n1.corp.example/media/a/rtc'),
      at('wss://n1.corp.example/media/a/rtc'),
      at('wss://n1.corp.example/media/a/rtc'),
    );
    stub.calls.mediaSignal('lost');
    await stub.advance(8_000);
    stub.calls.mediaSignal('back');
    await stub.advance(30_000);
    expect(locates(stub)).toBe(3); // at 2, 5 and 8 s, each answered "the same place"
    expect(stub.port.connects).toHaveLength(1);
    expect(stub.calls.getState().current?.out).toBeUndefined();
  });

  it('the library reconnecting asks at once; a move connects at once', async () => {
    const stub = await connected();
    stub.answer(locate, at('wss://n1.corp.example/media/b/rtc'));
    stub.calls.mediaSignal('reconnecting');
    await stub.settle();
    expect(locates(stub)).toBe(1);
    expect(stub.port.connects.at(-1)).toBe('wss://n1.corp.example/media/b/rtc');
  });

  it('a pair the port never took is dropped after 20 s; the late attach locates until it connects', async () => {
    const stub = createStub();
    stub.calls.attachMedia(stub.port)(); // no port while the seat is taken
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    await inCall(stub);
    await stub.advance(20_000);
    expect(stub.clock.pending).toBe(0); // nothing holds the pair (or its token) any more
    stub.answer(locate, 'drop', at('wss://n1.corp.example/media/b/rtc'));
    stub.calls.attachMedia(stub.port);
    await stub.settle();
    expect(locates(stub)).toBe(1); // lost: asked again, not given up
    expect(stub.port.connects).toEqual([]);
    await stub.advance(LOCATE_REPEAT_MS);
    expect(stub.port.connects).toEqual(['wss://n1.corp.example/media/b/rtc']);
    await stub.advance(60_000);
    expect(locates(stub)).toBe(2);
  });

  it('a locate that finds the seat taken elsewhere releases the media', async () => {
    const stub = await connected();
    stub.answer(locate, { status: 409, json: { status: 409, code: 'seat_moved' } });
    stub.calls.mediaSignal('reconnecting');
    await stub.settle();
    expect(stub.calls.getState().current?.out).toBe('elsewhere');
    expect(stub.port.disconnects).toBe(1);
  });
});

describe('calls: a person added to or taken out of a conversation while its call runs', () => {
  const meeting = {
    ...ringingDto(4, ''),
    kind: 'CALL_KIND_MEETING',
    state: 'CALL_STATE_ACTIVE',
    ringDeadline: undefined,
    seat: undefined,
  };

  it('an added person learns of the live call at once; a removed one loses it', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    const reads = (): number =>
      stub.requests.filter((r) => r.method === 'GET' && r.path === '/api/v1/calls').length;
    expect(reads()).toBe(1);
    stub.membership({ added: [CALLER] }); // somebody else: nothing to learn
    await stub.advance(1_000);
    expect(reads()).toBe(1);
    stub.list = [meeting];
    // Several at once (a team's channels) are one read.
    stub.membership({ added: [CALLER, ME.toUpperCase()] });
    stub.membership({ added: [ME] });
    await stub.advance(1_000);
    expect(reads()).toBe(2);
    expect(stub.calls.getState().calls).toMatchObject([
      { id: CALL, conversationId: DM, me: 'none', canJoin: true },
    ]);
    stub.list = [];
    stub.membership({ removed: [ME] });
    await stub.advance(1_000);
    expect(stub.calls.getState().calls).toEqual([]);
    // Put back while the call stands at the same version: a late hint of it says nothing, the list does.
    stub.hint({ kind: 3, state: ACTIVE, version: 4n });
    expect(stub.calls.getState().calls).toEqual([]);
    stub.list = [meeting];
    stub.membership({ added: [ME] });
    await stub.advance(1_000);
    expect(stub.calls.getState().calls).toMatchObject([{ id: CALL, me: 'none', canJoin: true }]);
  });
});

describe('calls: the seat ended because its media was gone, the call goes on (P48)', () => {
  const READ = `GET /api/v1/calls/${CALL}`;
  const LOCATE = `POST /api/v1/calls/${CALL}/locate`;
  let mine = '';

  /** The meeting (a link's unless `conversation`) at `version`, the person's row as given. */
  const meeting = (
    version: number,
    state: string,
    place: string,
    seat?: string,
    conversation = false,
  ) => ({
    ...ringingDto(version, ''),
    kind: 'CALL_KIND_MEETING',
    state: `CALL_STATE_${state}`,
    ringDeadline: undefined,
    ...(conversation ? {} : { conversationId: undefined }),
    seat: {
      state: `CALL_PARTICIPANT_STATE_${place}`,
      role: 'participant',
      ...(seat === undefined ? {} : { requestId: seat }),
    },
  });
  const answered = (stub: Stub, call: unknown): Scripted => ({
    status: 200,
    json: { call, serverTime: stub.serverTime },
  });
  const moved: Scripted = { status: 409, json: { status: 409, code: 'seat_moved' } };
  const out = (stub: Stub) => stub.calls.getState().current?.out;

  /** This device is in the meeting, its media connected. */
  async function joined(conversation = false): Promise<Stub> {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.answer(`POST /api/v1/calls/${CALL}/join`, (request) => {
      mine = String(request.body?.requestId);
      return {
        status: 200,
        json: {
          call: meeting(2, 'ACTIVE', 'JOINED', mine, conversation),
          media: { url: 'wss://n1.corp.example/media/a/rtc', token: 'media-token' },
          serverTime: stub.serverTime,
        },
      };
    });
    expect((await stub.calls.join(CALL)).ok).toBe(true);
    return stub;
  }

  it('the list after the reconnect shows the row left: dropped, the media released, joined again', async () => {
    const stub = await joined(true);
    stub.list = [meeting(3, 'ACTIVE', 'LEFT', undefined, true)];
    stub.welcome();
    await stub.settle();
    expect(stub.calls.getState().current).toMatchObject({
      out: 'dropped',
      locating: false,
      call: { here: false, me: 'left', canJoin: true },
    });
    expect(stub.port.disconnects).toBe(1);
    stub.answer(`POST /api/v1/calls/${CALL}/join`, (request) => ({
      status: 200,
      json: {
        call: meeting(4, 'ACTIVE', 'JOINED', String(request.body?.requestId), true),
        media: { url: 'wss://n1.corp.example/media/a/rtc', token: 'media-token' },
        serverTime: stub.serverTime,
      },
    }));
    expect((await stub.calls.join(CALL)).ok).toBe(true);
    expect(stub.calls.getState().current).toMatchObject({ call: { here: true } });
    expect(out(stub)).toBeUndefined();
  });

  it('a link meeting missing from the list is read before anything is said', async () => {
    const stub = await joined();
    stub.answer(READ, answered(stub, meeting(3, 'ACTIVE', 'LEFT')));
    stub.welcome();
    await stub.settle();
    expect(out(stub)).toBe('dropped');
    // It ended while the note stood: the next reconnect says so.
    stub.answer(READ, answered(stub, meeting(5, 'ENDED', 'LEFT')));
    stub.welcome();
    await stub.settle();
    expect(out(stub)).toBe('ended');
  });

  it('missing from the list while the seat stands: nothing is said, the media stays', async () => {
    const stub = await joined();
    stub.answer(READ, 'drop', 'drop', 'drop', answered(stub, meeting(2, 'ACTIVE', 'JOINED', mine)));
    stub.welcome();
    await stub.advance(500);
    await stub.advance(1_000); // the read's own retries are used up: asked again, not given up
    expect(out(stub)).toBeUndefined();
    await stub.advance(LOCATE_REPEAT_MS * 1.2);
    expect(stub.calls.getState().current).toMatchObject({ locating: false, call: { here: true } });
    expect(out(stub)).toBeUndefined();
    expect(stub.port.disconnects).toBe(0);
  });

  it.each([
    [
      'the row left: dropped',
      (stub: Stub) => answered(stub, meeting(3, 'ACTIVE', 'LEFT')),
      'dropped',
    ],
    [
      'another device: elsewhere',
      (stub: Stub) => answered(stub, meeting(3, 'ACTIVE', 'JOINED', SEAT)),
      'elsewhere',
    ],
    [
      'ended meanwhile: ended',
      (stub: Stub) => answered(stub, meeting(4, 'ENDED', 'LEFT')),
      'ended',
    ],
  ])('a locate that finds the seat not held here reads the call: %s', async (_, read, reason) => {
    const stub = await joined();
    stub.answer(LOCATE, moved);
    stub.answer(READ, read(stub));
    stub.calls.mediaSignal('gone');
    await stub.settle();
    expect(out(stub)).toBe(reason);
    await stub.advance(60_000);
    expect(stub.requests.filter((r) => r.path.endsWith('/locate'))).toHaveLength(1);
  });

  it('a hint with the row left: the read tells a drop from a lost membership, and the media goes with it', async () => {
    const left = { kind: 3, state: ACTIVE, version: 3n, ownState: 3 };
    const stub = await joined(true);
    stub.answer(READ, answered(stub, meeting(3, 'ACTIVE', 'LEFT', undefined, true)));
    stub.hint(left);
    // Until the answer the window stays as it is ("reconnecting"), not back at its check.
    expect(stub.port.disconnects).toBe(0);
    expect(stub.calls.getState().current).toMatchObject({ locating: true, call: { here: true } });
    expect(out(stub)).toBeUndefined();
    await stub.settle();
    expect(out(stub)).toBe('dropped');
    expect(stub.port.disconnects).toBe(1);
    // The call's end reaches the note; the person's own join from another device would too.
    stub.hint({ kind: 3, state: ENDED, version: 4n });
    expect(out(stub)).toBe('ended');

    const other = await joined(true);
    other.hint(left); // the read answers 404: no longer a member
    await other.settle();
    expect(out(other)).toBe('not-member');
  });
});

describe('calls: a role change in a meeting reaches the device through the media, not a hint (P50)', () => {
  const MEETING = 3;
  const meetingDto = (version: number, role: string, requestId: unknown) => ({
    id: CALL,
    kind: 'CALL_KIND_MEETING',
    state: 'CALL_STATE_ACTIVE',
    version: version.toString(),
    startedBy: '0190f0a1-0000-7000-8000-0000000000a1',
    startedAt: '2026-12-14T10:00:00.000Z',
    conversationId: DM,
    seat: { state: 'CALL_PARTICIPANT_STATE_JOINED', role, requestId },
  });
  const reads = (stub: Stub): number =>
    stub.requests.filter((r) => r.method === 'GET' && r.path === `/api/v1/calls/${CALL}`).length;

  /** The device joined the meeting at version 2: its seat, its media connected. */
  async function inMeeting(): Promise<{ stub: Stub; seat: string }> {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.answer(`POST /api/v1/calls/${CALL}/join`, (request) => ({
      status: 200,
      json: {
        call: meetingDto(2, 'participant', request.body?.requestId),
        media: { url: 'wss://n1.corp.example/media/a/rtc', token: 'media-token' },
        serverTime: stub.serverTime,
      },
    }));
    expect((await stub.calls.join(CALL)).ok).toBe(true);
    const seat = String(stub.requests.find((r) => r.path.endsWith('/join'))?.body?.requestId);
    return { stub, seat };
  }

  it('a hint at a newer version that shows nothing new reads nothing: own media joins, role changes, the link repair', async () => {
    const { stub, seat } = await inMeeting();
    // Others came and went (no hint to this device); then its own hints at newer versions, each
    // showing the same state, place and seat: its own media connecting (v5), a role change (v8),
    // and the mesh's repair re-sending it at the current version (v12) twice.
    for (const version of [5n, 8n, 12n, 12n])
      stub.hint({ version, kind: MEETING, state: ACTIVE, ownState: P_JOINED, seatRequestId: seat });
    await stub.advance(60_000);
    expect(reads(stub)).toBe(0);
    expect(stub.calls.getState().current?.call).toMatchObject({ role: 'participant' });
  });

  it("the media reconnecting: the locate's answer carries the seat's role (T6)", async () => {
    const { stub } = await inMeeting();
    stub.answer(`POST /api/v1/calls/${CALL}/locate`, (request) => ({
      status: 200,
      json: {
        call: meetingDto(4, 'cohost', request.body?.requestId),
        media: { url: 'wss://n1.corp.example/media/a/rtc', token: 'media-token' },
        serverTime: stub.serverTime,
      },
    }));
    // Made co-host while the media rejoins: the locate asked at once is answered after the change.
    stub.calls.mediaSignal('reconnecting');
    await stub.settle();
    expect(stub.calls.getState().current?.call).toMatchObject({ role: 'cohost', canEnd: true });
    // A change committed after the last locate's answer and before the new session joined reaches
    // no session: the page reads the person's list once after each media session connected (P53).
    stub.calls.mediaSignal('back');
    await stub.advance(60_000);
    expect(reads(stub)).toBe(0);
  });

  it("refresh: one read of the person's list, and the seat's role comes from it, also at a version already held (P53)", async () => {
    const { stub, seat } = await inMeeting();
    // The hint of the change raised the version already; the list's answer carries the role.
    stub.hint({
      version: 3n,
      kind: MEETING,
      state: ACTIVE,
      ownState: P_JOINED,
      seatRequestId: seat,
    });
    stub.list = [meetingDto(3, 'cohost', seat)];
    const lists = stub.requests.filter((r) => r.path === '/api/v1/calls').length;
    await stub.calls.refresh();
    expect(stub.requests.filter((r) => r.path === '/api/v1/calls')).toHaveLength(lists + 1);
    expect(reads(stub)).toBe(0);
    expect(stub.calls.getState().current?.call).toMatchObject({ role: 'cohost', canEnd: true });
  });
});

describe('calls: the session ends, the call ends (T12)', () => {
  it('a revoked or expired session stops every ring and the media, and sends nothing', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    stub.hint({
      version: 1n,
      callId: '0190f0a1-0000-7000-8000-0000000000d9',
      ownState: P_RINGING,
      ringRemainingMs: 30_000,
    });
    await inCall(stub);
    const before = stub.requests.length;
    stub.sessionEnded();
    await stub.settle();
    expect(stub.calls.getState()).toMatchObject({ available: false, ringing: [], calls: [] });
    expect(stub.calls.getState().current?.out).toBe('signed-out');
    expect(stub.port.disconnects).toBe(1);
    expect(stub.requests.length).toBe(before);
    expect(stub.clock.pending).toBe(0);
  });

  it('sign-out leaves the call first, then stops', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    await inCall(stub);
    stub.answer(`POST /api/v1/calls/${CALL}/leave`, {
      status: 200,
      json: { call: ringingDto(9, '2026-12-14T10:00:30.000Z'), serverTime: stub.serverTime },
    });
    await stub.calls.dispose({ leave: true });
    expect(stub.requests.at(-1)).toMatchObject({ path: `/api/v1/calls/${CALL}/leave` });
    expect(stub.port.disconnects).toBe(1);
    expect(await stub.calls.accept(CALL)).toEqual({ ok: false, problem: 'unavailable' });
  });
});

describe('calls: the view', () => {
  it("counts the call's length from the server's time, whatever the device's wall clock says (P40 b)", async () => {
    const stub = createStub({ wallClockOffsetMs: -600_000 }); // ten minutes behind
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    stub.answer(`POST /api/v1/calls/${CALL}/accept`, (request) => ({
      status: 200,
      json: {
        call: {
          ...ringingDto(2, '2026-12-14T10:00:30.000Z'),
          state: 'CALL_STATE_ACTIVE',
          answeredAt: '2026-12-14T10:00:00.000Z',
          seat: { state: 'CALL_PARTICIPANT_STATE_JOINED', requestId: request.body?.requestId },
        },
        media: { url: 'wss://n1.corp.example/media/a/rtc', token: 'media-token' },
        serverTime: '2026-12-14T10:01:30.000Z', // the call has lasted 90 s by the server's clock
      },
    }));
    await stub.calls.accept(CALL);
    await stub.advance(5_000);
    const current = stub.calls.getState().current;
    expect(current?.via).toBe('answer');
    expect(stub.clock.time - (current?.beganAt ?? NaN)).toBe(95_000);
  });

  it('says who may cancel and end, and what the caller sees', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({
      version: 1n,
      startedBy: ME,
      ownState: P_JOINED,
      seatRequestId: SEAT,
      ringRemainingMs: 30_000,
    });
    expect(stub.calls.getState().calls[0]).toMatchObject({
      startedByMe: true,
      canCancel: true,
      canEnd: true,
      ringing: false,
      conversationId: DM,
    });
  });

  it('rings without sound while the person is in another call (K8)', async () => {
    const stub = createStub();
    stub.welcome();
    await stub.settle();
    stub.hint({ version: 1n, ownState: P_RINGING, ringRemainingMs: 30_000 });
    await inCall(stub);
    const other = '0190f0a1-0000-7000-8000-0000000000d2';
    stub.hint({
      version: 1n,
      callId: other,
      conversationId: '',
      kind: 2,
      ownState: P_RINGING,
      ringRemainingMs: 30_000,
    });
    expect(stub.calls.getState().ringing).toMatchObject([
      { id: other, ringing: true, silent: true },
    ]);
    // Answering it as the caller cancels: refused, and the call the person is in is kept.
    stub.answer(`POST /api/v1/calls/${other}/accept`, {
      status: 409,
      json: { status: 409, code: 'call_ended' },
    });
    expect(await stub.calls.accept(other)).toEqual({ ok: false, problem: 'ended' });
    await stub.settle();
    expect(stub.calls.getState().current).toMatchObject({ call: { id: CALL, here: true } });
    expect(stub.port.disconnects).toBe(0);
    expect(stub.requests.some((r) => r.path.endsWith('/leave'))).toBe(false);
    // A granted seat elsewhere: only then is the first call left, after the answer.
    stub.answer(`POST /api/v1/calls/${other}/accept`, (request) => ({
      status: 200,
      json: {
        call: {
          ...ringingDto(2, '2026-12-14T10:00:30.000Z', { id: other, kind: 'CALL_KIND_GROUP' }),
          state: 'CALL_STATE_ACTIVE',
          seat: { state: 'CALL_PARTICIPANT_STATE_JOINED', requestId: request.body?.requestId },
        },
        media: { url: 'wss://n1.corp.example/media/c/rtc', token: 'media-token' },
        serverTime: stub.serverTime,
      },
    }));
    expect(await stub.calls.accept(other)).toMatchObject({ ok: true, call: { here: true } });
    await stub.settle();
    const order = stub.requests.map((r) => r.path).filter((p) => /accept|leave/.test(p));
    expect(order.slice(-2)).toEqual([
      `/api/v1/calls/${other}/accept`,
      `/api/v1/calls/${CALL}/leave`,
    ]);
    expect(stub.port.disconnects).toBe(1);
    expect(stub.calls.getState().current?.call.id).toBe(other);
  });
});
