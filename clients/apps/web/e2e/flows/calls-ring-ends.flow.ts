// Flow D1 (flows.md, m5-e2e-calls): the ways a ring ends, with the real node and media server. In
// one direct conversation: the callee declines; the caller cancels while it rings; nobody answers
// and the ring ends by itself at the server's time (no device rings two seconds past it, exit line
// 4 b); the missed call is counted in the callee's list and its card reads the same in both
// timelines. Between them an answered call that the callee hangs up: the caller calls back at once,
// while the note of its end is shown; her microphone does not open then, and the administrator's
// report holds the error's name. The server holds the outcomes, and the media server no room after.
import { expect, test } from './fixtures.ts';
import type { Person } from './fixtures.ts';
import { chatList, openConversation, send, startDirectChat, textsOf } from './chat.ts';
import { mediaSkipReason, liveKitRooms } from '../rig/media.ts';
import type { Texts } from './text.ts';
import {
  callNote,
  callWindow,
  cardLine,
  MEDIA_WAIT,
  PEOPLE_CALLS_REAL,
  ringBox,
  serverCall,
  startCall,
} from './calls-real.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

/** The card's one line ("Arama, reddedildi"), as the app writes it. */
function cardText(t: Texts, how: 'callDeclined' | 'callCancelled' | 'callMissed'): string {
  return t.text('callLine', { what: t.text('callCall'), how: t.text(how) });
}

/** The caller's window says the call is over and is dismissed. */
async function callerSeesEnd(caller: Person, t: Texts): Promise<void> {
  const note = callNote(caller.page, t, t.calls('outEnded'));
  await expect(note).toBeVisible({ timeout: MEDIA_WAIT });
  await caller.page.getByRole('button', { name: t.calls('dismiss'), exact: true }).click();
  await expect(note).toBeHidden();
}

test('ring ends: declined, cancelled, not answered; the missed call is counted and carded', async ({
  person,
  rig,
}) => {
  test.setTimeout(240_000);
  const [ada, can] = await Promise.all(
    PEOPLE_CALLS_REAL.ringEnds.map((ordinal) => person(ordinal, { node: 'media' })),
  );
  if (ada === undefined || can === undefined) throw new Error('two people');
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'Birazdan arayacağım.');
  await openConversation(can.page, t, conversationId);
  const ring = ringBox(can.page, ada.displayName);
  const adaWindow = callWindow(ada.page, t, can.displayName);

  // 1. Can declines: the ring goes, Ada's call is over, the card says "declined" on both sides.
  const declined = await startCall(ada.page, t, conversationId);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(adaWindow).toBeVisible({ timeout: MEDIA_WAIT });
  await ring.getByRole('button', { name: t.callKit('decline'), exact: true }).click();
  await expect(ring).toBeHidden({ timeout: MEDIA_WAIT });
  await callerSeesEnd(ada, t);
  expect((await serverCall(ada, declined)).call.outcome).toBe('CALL_OUTCOME_DECLINED');
  for (const someone of [ada, can])
    await expect(cardLine(someone.page, declined)).toHaveText(cardText(t, 'callDeclined'), {
      timeout: MEDIA_WAIT,
    });

  // Answered, then Can hangs up: Ada's window says the call is over, and she calls straight back
  // while the note is on the screen: nothing lies over the header's button (`trial`: Playwright
  // finds the button under the pointer without pressing it; the bound is shorter than the note's ten
  // seconds, so a button covered for as long as the note stays fails here).
  const answered = await startCall(ada.page, t, conversationId);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await ring.getByRole('button', { name: t.callKit('answer'), exact: true }).click();
  const canWindow = callWindow(can.page, t, ada.displayName);
  await expect(canWindow).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(adaWindow).toBeVisible({ timeout: MEDIA_WAIT });
  await canWindow.getByRole('button', { name: t.callKit('leave'), exact: true }).click();
  const endedNote = callNote(ada.page, t, t.calls('outEnded'));
  await expect(endedNote).toBeVisible({ timeout: MEDIA_WAIT });
  const callAgain = ada.page.getByRole('button', { name: t.calls('startCall'), exact: true });
  await callAgain.click({ trial: true, timeout: 4_000 });
  expect(await endedNote.isVisible(), 'the note is still shown when she presses').toBe(true);

  // Her microphone does not open this time (another program holds it): the administrator's report
  // gets the browser's name for it and which device, nothing of the message (it names the device).
  await ada.page.evaluate(() => {
    navigator.mediaDevices.getUserMedia = () =>
      Promise.reject(new DOMException('Headset 4711 is busy', 'NotReadableError'));
  });
  const reported = ada.page.waitForResponse(
    // The page's loss audit posts its own report (`audit_completed`) to the same address.
    (response) =>
      new URL(response.url()).pathname === '/api/v1/client-errors' &&
      (response.request().postDataJSON() as { kind: string }).kind === 'operation_failed',
    { timeout: MEDIA_WAIT },
  );

  // 2. Ada cancels while it rings (she leaves her window): Can's ring goes, "the caller gave up".
  const cancelled = await startCall(ada.page, t, conversationId);
  await expect(endedNote).toBeHidden();
  const report = await reported;
  expect(report.status(), 'the server takes the report').toBe(204);
  expect(report.request().postDataJSON()).toEqual({
    kind: 'operation_failed',
    message: 'NotReadableError: microphone could not be opened',
    occurredAt: expect.any(String) as unknown,
    platform: 'web',
    appVersion: expect.any(String) as unknown,
    context: { source: 'error', device: 'microphone' },
  });
  // The browser's own again.
  await ada.page.evaluate(() => {
    delete (navigator.mediaDevices as Partial<MediaDevices>).getUserMedia;
  });
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(adaWindow).toBeVisible({ timeout: MEDIA_WAIT });
  await adaWindow.getByRole('button', { name: t.callKit('leave'), exact: true }).click();
  await expect(adaWindow).toBeHidden({ timeout: MEDIA_WAIT });
  await expect(ring).toBeHidden({ timeout: MEDIA_WAIT });
  expect((await serverCall(ada, cancelled)).call.outcome).toBe('CALL_OUTCOME_CANCELLED');
  for (const someone of [ada, can])
    await expect(cardLine(someone.page, cancelled)).toHaveText(cardText(t, 'callCancelled'), {
      timeout: MEDIA_WAIT,
    });

  // Can has read both cards (his read cursor is at the end), so what the list counts next is new.
  await expect
    .poll(async () => {
      const sync = await can.api.get<{
        conversations: { id: string; lastSeq: string; lastReadSeq: string }[];
      }>('/api/v1/sync');
      const state = sync.conversations.find((entry) => entry.id === conversationId);
      return state === undefined ? null : state.lastReadSeq === state.lastSeq;
    })
    .toBe(true);

  // 3. Nobody answers. Can is elsewhere in the app (the conversation is not open): his ring ends by
  // itself at the server's time, not two seconds past it, and not before.
  await can.page.goto('/chat');
  await expect(chatList(can.page, t)).toBeVisible();
  const missed = await startCall(ada.page, t, conversationId);
  const ringing = await serverCall(ada, missed);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  const deadline =
    Date.parse((ringing.call as { ringDeadline?: string }).ringDeadline ?? '') -
    Date.parse(ringing.serverTime) +
    Date.now();
  expect(Number.isNaN(deadline)).toBe(false);
  await expect(ring).toBeHidden({ timeout: deadline - Date.now() + 2_000 });
  const stoppedAt = Date.now();
  expect(stoppedAt, 'the ring did not stop before the server time').toBeGreaterThan(
    deadline - 1_000,
  );
  test.info().annotations.push({
    type: 'ring end',
    description: `the ring stopped ${String(stoppedAt - deadline)} ms after the server's time`,
  });
  await callerSeesEnd(ada, t);
  const held = (await serverCall(ada, missed)).call;
  expect(held.outcome).toBe('CALL_OUTCOME_MISSED');
  expect(held.answeredAt).toBeUndefined();

  // The missed call's count: the card is one unread row in Can's list, its line is the card's.
  const row = chatList(can.page, t).getByRole('listitem').filter({ hasText: ada.displayName });
  await expect(row).toContainText(t.sidebar('unread', { count: 1 }), { timeout: MEDIA_WAIT });
  await expect(row).toContainText(cardText(t, 'callMissed'));
  // Its card, the same in both timelines.
  await openConversation(can.page, t, conversationId);
  for (const someone of [ada, can])
    await expect(cardLine(someone.page, missed)).toHaveText(cardText(t, 'callMissed'), {
      timeout: MEDIA_WAIT,
    });

  // The media server holds none of the rooms.
  await expect
    .poll(
      async () => {
        const rooms = await liveKitRooms(rig.runDir);
        return [declined, answered, cancelled, missed].filter((id) => rooms.includes(id));
      },
      { timeout: 60_000 },
    )
    .toEqual([]);
});
