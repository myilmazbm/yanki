// Flows E7 and E8 (flows.md, m5-fix-calls-client): what a page says of a meeting that runs without
// its person, against the real media server.
// - E7: a person of a link's meeting is cut off all the way (as E2b and D10 cut) until the server
//   has given their seat up (P48: 45 s after the media server found them gone, and a pass). The
//   meeting goes on, and the page that returns says so: the connection was lost, the call goes on;
//   neither "ended" nor "on another device". The link's meeting has no band: the note stays and has
//   the way back, through the check, with the microphone off: they had muted it.
// - E8: a person added to a group while its meeting runs sees "live, join" at once, on a page that
//   is neither reloaded nor reconnected; taken out of the group, they lose it.
import { randomUUID } from 'node:crypto';
import { createTranslator } from '@yanki/i18n';
import { droppedMessages } from '../../src/features/calls/dropped/messages.ts';
import { mediaSkipReason } from '../rig/media.ts';
import { band, callNote, seatOf, serverCall } from './calls-real.ts';
import { openConversation, openFromList, textsOf } from './chat.ts';
import {
  createMeeting,
  expect,
  hearsAudio,
  joinByLink,
  joinPastCheck,
  linkOf,
  liveKitParticipants,
  MEDIA_WAIT,
  meetingWindow,
  test,
  watchMedia,
} from './meetings.ts';
import { PEOPLE_E } from './people.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

/** The media server's finding (~20 s), the seat's 45 s, a 30 s reconciliation pass, and room to spare. */
const SEAT_GONE_WAIT = 150_000;

const GROUP = 'Süren toplantı';

test('E7: cut off until the seat is given up, the page that returns says the call goes on and takes the person back', async ({
  person,
  guest,
}) => {
  test.setTimeout(420_000);
  const title = 'Kopan bağlantı';
  const ada = await person(PEOPLE_E.dropped[0], { node: 'media' });
  await watchMedia(ada.context);
  const ben = await guest(PEOPLE_E.dropped[1], { cuttable: true });
  const t = textsOf(ada);
  const td = createTranslator(droppedMessages, ada.locale);
  const meeting = await createMeeting(ada.api, { title });
  const { id } = meeting;
  const link = linkOf(new URL(ada.page.url()).origin, meeting);
  await joinByLink(ada.page, t, link, title);
  const benWindow = await joinByLink(ben.page, t, link, title);
  await hearsAudio(ada.page, id, ben.userId, 'Ada hears Ben');
  const microphone = { name: t.callKit('microphone'), exact: true };
  await benWindow.getByRole('button', microphone).click();
  await expect(benWindow.getByRole('button', microphone)).toHaveAttribute('aria-pressed', 'false');

  const cutAt = Date.now();
  await ben.cut();
  await expect
    .poll(async () => seatOf((await serverCall(ada, id)).call, ben.userId), {
      timeout: SEAT_GONE_WAIT,
      intervals: [1_000],
      message: "the server gave Ben's seat up",
    })
    .toBe('CALL_PARTICIPANT_STATE_LEFT');
  const gone = Date.now() - cutAt;
  // Every sentence of the calls' region from now on.
  await ben.page.evaluate(() => {
    const said = new Set<string>();
    (window as unknown as { __yankiE2eSaid: Set<string> }).__yankiE2eSaid = said;
    setInterval(() => {
      for (const p of document.querySelectorAll('section p')) said.add(p.textContent);
    }, 50);
  });
  const restored = Date.now();
  await ben.restore();
  await expect(callNote(ben.page, t, t.calls('outDropped'))).toBeVisible({ timeout: MEDIA_WAIT });
  console.info(
    `[e2e] E7: the seat was given up ${String(gone)} ms after the cut; the page said so ${String(Date.now() - restored)} ms after the connection returned`,
  );
  // The note stays (the ordinary ones close after 10 s), and nothing else was said before it.
  await ben.page.waitForTimeout(12_000);
  await expect(callNote(ben.page, t, t.calls('outDropped'))).toBeVisible();
  const said = await ben.page.evaluate(() => [
    ...(window as unknown as { __yankiE2eSaid: Set<string> }).__yankiE2eSaid,
  ]);
  for (const wrong of ['outEnded', 'outElsewhere'] as const)
    expect(said).not.toContain(t.calls(wrong));
  expect((await serverCall(ada, id)).call.state).toBe('CALL_STATE_ACTIVE');

  await ben.page.getByRole('button', { name: td('rejoin'), exact: true }).click();
  const check = ben.page.locator('[data-call-window="check"]');
  await expect(check.getByRole('button', microphone)).toHaveAttribute('aria-pressed', 'false', {
    timeout: MEDIA_WAIT,
  });
  await check.getByRole('button', { name: t.callRoom('checkJoin'), exact: true }).click();
  const again = meetingWindow(ben.page, t, title);
  await expect(again.locator('[data-meeting]')).toBeVisible({ timeout: MEDIA_WAIT });
  expect(seatOf((await serverCall(ada, id)).call, ben.userId)).toBe(
    'CALL_PARTICIPANT_STATE_JOINED',
  );
  // Joined and silent: the media server gets no live microphone of his until he turns it on.
  const live = async () =>
    (await liveKitParticipants(id))
      .find((p) => p.identity === ben.userId)
      ?.tracks.filter((track) => !track.muted).length;
  await expect.poll(live, { timeout: MEDIA_WAIT }).toBe(0);
  await ben.page.waitForTimeout(2_000);
  expect(await live()).toBe(0);
  await again.getByRole('button', microphone).click();
  await hearsAudio(ada.page, id, ben.userId, 'Ada hears Ben again');
});

test('E8: a person added while the meeting runs sees it at once; taken out, they lose it', async ({
  person,
}) => {
  test.setTimeout(180_000);
  const [ada, can, cem] = await Promise.all(
    PEOPLE_E.added.map((ordinal) => person(ordinal, { node: 'media' })),
  );
  if (ada === undefined || can === undefined || cem === undefined) throw new Error('three people');
  const t = textsOf(ada);
  const { conversation } = await ada.api.post<{ conversation: { id: string } }>(
    '/api/v1/conversations/group',
    { requestId: randomUUID(), memberUserIds: [can.userId], title: GROUP },
  );
  const { id } = conversation;
  await openConversation(ada.page, t, id);
  await ada.page.getByRole('button', { name: t.calls('startMeeting'), exact: true }).click();
  await joinPastCheck(ada.page, t);

  let renewed = 0;
  cem.page.on('websocket', () => (renewed += 1));
  cem.page.on('load', () => (renewed += 1));
  await ada.api.post(`/api/v1/conversations/${id}/members`, { userIds: [cem.userId] });
  await openFromList(cem.page, t, GROUP);
  await expect(band(cem.page)).toContainText(t.calls('bandMeeting'), { timeout: 10_000 });
  expect(renewed, 'the page was neither reloaded nor reconnected').toBe(0);
  await band(cem.page)
    .getByRole('button', { name: t.calls('joinCall'), exact: true })
    .click();
  await joinPastCheck(cem.page, t);

  // Taken out of the group while in its meeting: he is told that, not that the meeting ended, and
  // the window does not fall back to the check before joining while the page asks why.
  await cem.page.evaluate(() => {
    new MutationObserver(() => {
      if (document.querySelector('[data-call-window="check"]') !== null)
        document.documentElement.dataset.e8Check = 'seen';
    }).observe(document.body, { subtree: true, childList: true, attributes: true });
  });
  expect(await ada.api.status('DELETE', `/api/v1/conversations/${id}/members/${cem.userId}`)).toBe(
    200,
  );
  await expect(callNote(cem.page, t, t.calls('outNotMember'))).toBeVisible({ timeout: 10_000 });
  await expect(cem.page.locator('[data-call-window]')).toHaveCount(0);
  await expect(cem.page.locator('html')).not.toHaveAttribute('data-e8-check');
  await expect(band(cem.page).getByRole('button')).toHaveCount(0);

  // Put back while nothing else happened in the meeting: the band is there again.
  renewed = 0; // his own media connection counted while he was in the meeting
  await ada.api.post(`/api/v1/conversations/${id}/members`, { userIds: [cem.userId] });
  await openFromList(cem.page, t, GROUP);
  await expect(
    band(cem.page).getByRole('button', { name: t.calls('joinCall'), exact: true }),
  ).toBeVisible({ timeout: 10_000 });
  expect(renewed, 'the page was neither reloaded nor reconnected').toBe(0);
  await expect(ada.page.locator('[data-call-window="call"]')).toBeVisible();
});
