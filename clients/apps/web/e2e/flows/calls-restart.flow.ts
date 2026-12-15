// Flows D6-D8 (flows.md, m5-e2e-calls): the media server restarts in the middle of a call (P29,
// P46). The rig stops its own LiveKit as a crash would and starts it again (rig: the same binary,
// ports and key; only the rig's process is touched); the media server has lost every room.
// - D6: a 1:1 call; both come back into the rebuilt room and the call goes on. The time each needs
//   (from the media server's return to their page decoding video again) is measured for each
//   outage of `YANKIE2E_RESTART_OUTAGES` (seconds, default "0,10"; docs/m5-measurements.md).
// - D7: a group call; one never comes back (his page is closed during the outage), the two who
//   come back hang up within P46's 45 seconds. The call ends completed, by the product's own
//   judgement of the absent seat, not as failed by the media server's room timer.
// - D8: a 1:1 call; nobody comes back (both pages are closed during the outage). The product
//   rebuilds the room itself, finds both gone and ends the call completed; the media server keeps
//   no room.
import { randomUUID } from 'node:crypto';
import { liveKitRooms, mediaSkipReason } from '../rig/media.ts';
import { expect, test } from './fixtures.ts';
import type { Person, PersonOptions } from './fixtures.ts';
import { openConversation, send, startDirectChat, textsOf } from './chat.ts';
import type { Texts } from './text.ts';
import {
  backAfter,
  callWindow,
  cameraOn,
  decodes,
  liveKitRoomTimers,
  MEDIA_WAIT,
  mediaPerson,
  PEOPLE_CALLS_REAL,
  restartLiveKit,
  ringBox,
  seatOf,
  serverCall,
  startCall,
} from './calls-real.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

/** The outages D6 measures, in seconds. */
const OUTAGES = (process.env.YANKIE2E_RESTART_OUTAGES ?? '0,10')
  .split(',')
  .map((value) => Number(value.trim()))
  .filter((value) => Number.isFinite(value) && value >= 0);

/** Long enough for P46's 45 s, a reconciliation pass (30 s), and the media server's webhook. */
const END_WAIT = 180_000;

type PersonOf = (ordinal: number, options?: PersonOptions) => Promise<Person>;

/** A 1:1 call between `ordinals`, answered, both cameras on, video both ways. */
async function directCall(person: PersonOf, ordinals: readonly [number, number]) {
  const [ada, can] = await Promise.all(ordinals.map((ordinal) => mediaPerson(person, ordinal)));
  if (ada === undefined || can === undefined) throw new Error('two people');
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'Medya sunucusu yeniden başlayacak.');
  await openConversation(can.page, t, conversationId);
  const callId = await startCall(ada.page, t, conversationId);
  const ring = ringBox(can.page, ada.displayName);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await ring.getByRole('button', { name: t.callKit('answer'), exact: true }).click();
  const adaWindow = callWindow(ada.page, t, can.displayName);
  const canWindow = callWindow(can.page, t, ada.displayName);
  for (const window of [adaWindow, canWindow]) {
    await expect(window).toBeVisible({ timeout: MEDIA_WAIT });
    await cameraOn(window, t);
  }
  await decodes(ada, can);
  await decodes(can, ada);
  return { ada, can, t, callId, adaWindow, canWindow };
}

/** The call ended: its outcome, and how long after `from` the server held it ended. */
async function ending(someone: Person, callId: string, from: number) {
  let endedAfter = 0;
  await expect
    .poll(
      async () => {
        const held = (await serverCall(someone, callId)).call;
        if (held.state === 'CALL_STATE_ENDED' && endedAfter === 0) endedAfter = Date.now() - from;
        return held.state;
      },
      { timeout: END_WAIT, intervals: [1_000] },
    )
    .toBe('CALL_STATE_ENDED');
  return { outcome: (await serverCall(someone, callId)).call.outcome, endedAfter };
}

function note(line: string): void {
  console.info(`[e2e] ${line}`);
  test.info().annotations.push({ type: 'restart', description: line });
}

test('D6: the media server restarts in a 1:1 call; both come back and the call goes on', async ({
  person,
  rig,
}) => {
  test.setTimeout(240_000 + OUTAGES.reduce((sum, outage) => sum + outage * 1_000 + 60_000, 0));
  const { ada, can, t, callId, adaWindow, canWindow } = await directCall(
    person,
    PEOPLE_CALLS_REAL.restart,
  );
  for (const outage of OUTAGES) {
    expect(await liveKitRooms(rig.runDir)).toContain(callId);
    const ready = await restartLiveKit(rig.runDir, outage * 1_000);
    const [adaBack, canBack] = await Promise.all([
      backAfter(ada.page, ready, `Ada decodes Can again (outage ${String(outage)} s)`),
      backAfter(can.page, ready, `Can decodes Ada again (outage ${String(outage)} s)`),
    ]);
    note(
      `D6 outage ${String(outage)} s: back after the media server's return: Ada ${String(adaBack)} ms, Can ${String(canBack)} ms (apart ${String(Math.abs(adaBack - canBack))} ms)`,
    );
    // The call goes on in the rebuilt room: both seats, the room on the media server, the tiles.
    const held = (await serverCall(ada, callId)).call;
    expect(held.state).toBe('CALL_STATE_ACTIVE');
    expect(seatOf(held, ada.userId)).toBe('CALL_PARTICIPANT_STATE_JOINED');
    expect(seatOf(held, can.userId)).toBe('CALL_PARTICIPANT_STATE_JOINED');
    expect(await liveKitRooms(rig.runDir)).toContain(callId);
    await decodes(ada, can);
    await decodes(can, ada);
    await expect(adaWindow).toBeVisible();
    await expect(canWindow).toBeVisible();
  }
  // Still the same call past P46's time after the last move (no seat found absent).
  await adaWindow.getByRole('button', { name: t.callKit('leave'), exact: true }).click();
  expect((await ending(ada, callId, Date.now())).outcome).toBe('CALL_OUTCOME_COMPLETED');
  await expect.poll(() => liveKitRooms(rig.runDir), { timeout: 60_000 }).not.toContain(callId);
});

/** Leaves through the window's "leave". */
async function leave(someone: Person, t: Texts, name: string): Promise<void> {
  const window = callWindow(someone.page, t, name);
  await window.getByRole('button', { name: t.callKit('leave'), exact: true }).click();
  await expect(window).toBeHidden({ timeout: MEDIA_WAIT });
}

test('D7: one never comes back, the others hang up within the grace: the call ends completed', async ({
  person,
  rig,
}) => {
  test.setTimeout(420_000);
  const [ada, can, dan] = await Promise.all(
    PEOPLE_CALLS_REAL.restartGroup.map((ordinal) => mediaPerson(person, ordinal)),
  );
  if (ada === undefined || can === undefined || dan === undefined) throw new Error('three people');
  const t = textsOf(ada);
  const group = 'Gece ekibi';
  const created = await ada.api.post<{ conversation: { id: string } }>(
    '/api/v1/conversations/group',
    { requestId: randomUUID(), memberUserIds: [can.userId, dan.userId], title: group },
  );
  const groupId = created.conversation.id;
  for (const someone of [ada, can, dan]) await openConversation(someone.page, t, groupId);
  const callId = await startCall(ada.page, t, groupId);
  for (const someone of [can, dan]) {
    const ring = ringBox(someone.page, ada.displayName);
    await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
    await ring.getByRole('button', { name: t.callKit('answer'), exact: true }).click();
  }
  for (const someone of [ada, can]) {
    const window = callWindow(someone.page, t, group);
    await expect(window).toBeVisible({ timeout: MEDIA_WAIT });
    await cameraOn(window, t);
  }
  await expect(callWindow(dan.page, t, group)).toBeVisible({ timeout: MEDIA_WAIT });
  await decodes(ada, can);
  await decodes(can, ada);
  await decodes(dan, ada);

  // The media server goes; Dan's page goes with it (closed: nothing is sent, his seat stays).
  await dan.page.close();
  const ready = await restartLiveKit(rig.runDir, 0);
  const [adaBack, canBack] = await Promise.all([
    backAfter(ada.page, ready, 'Ada decodes Can again'),
    backAfter(can.page, ready, 'Can decodes Ada again'),
  ]);
  note(
    `D7: back after the media server's return: Ada ${String(adaBack)} ms, Can ${String(canBack)} ms`,
  );
  // The two who came back hang up at once, well within P46's 45 s: Dan's seat is still protected.
  await leave(ada, t, group);
  await leave(can, t, group);
  const left = Date.now();
  const held = (await serverCall(ada, callId)).call;
  expect(seatOf(held, dan.userId), "Dan's absent seat is protected").toBe(
    'CALL_PARTICIPANT_STATE_JOINED',
  );
  const end = await ending(ada, callId, left);
  note(
    `D7: the call ended ${String(end.endedAfter)} ms after the last return hung up: ${String(end.outcome)}`,
  );
  expect(end.outcome).toBe('CALL_OUTCOME_COMPLETED');
  expect(seatOf((await serverCall(ada, callId)).call, dan.userId)).toBe(
    'CALL_PARTICIPANT_STATE_LEFT',
  );
  await expect.poll(() => liveKitRooms(rig.runDir), { timeout: 60_000 }).not.toContain(callId);
});

test('D8: nobody comes back: the product rebuilds the room, finds both gone, ends it completed', async ({
  person,
  rig,
}) => {
  test.setTimeout(420_000);
  const { ada, can, callId } = await directCall(person, PEOPLE_CALLS_REAL.restartNobody);
  // The media server goes, and both pages with it.
  await ada.page.close();
  await can.page.close();
  const ready = await restartLiveKit(rig.runDir, 0);
  // The product's reconciliation finds the room gone and makes it again (P29); nobody joins it.
  let rebuiltAfter = 0;
  await expect
    .poll(
      async () => {
        const has = (await liveKitRooms(rig.runDir)).includes(callId);
        if (has && rebuiltAfter === 0) rebuiltAfter = Date.now() - ready;
        return has;
      },
      { timeout: 90_000, intervals: [1_000] },
    )
    .toBe(true);
  // The rebuilt room carries the product's own timers, as the media server itself reports them
  // (longer than the product's judgement of an absent seat: it decides, not the room's timer).
  expect(await liveKitRoomTimers(rig.runDir, callId)).toEqual({ empty: 120, departure: 120 });
  const end = await ending(ada, callId, ready);
  note(
    `D8: room rebuilt ${String(rebuiltAfter)} ms after the media server's return; the call ended ${String(end.endedAfter)} ms after it: ${String(end.outcome)}`,
  );
  expect(end.outcome).toBe('CALL_OUTCOME_COMPLETED');
  for (const someone of [ada, can])
    expect(seatOf((await serverCall(ada, callId)).call, someone.userId)).toBe(
      'CALL_PARTICIPANT_STATE_LEFT',
    );
  await expect.poll(() => liveKitRooms(rig.runDir), { timeout: 60_000 }).not.toContain(callId);
});
