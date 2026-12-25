// Flow E1 (flows.md, m5-e2e-meetings): a meeting by link, against the real media server. One person
// starts a meeting from the new-chat page and copies its link; a second opens the link and joins
// after the check before joining (reloading on it first shows it again, and publishes nothing); a
// third opens it signed out and joins after signing in. Each page really decodes the other two (the
// statistics of its own peer connections, tied to a person by LiveKit's participant list), the
// meeting views are drawn, and the people panel says who is host.
// The link's secret appears in no request line, socket address, console line or history entry of
// any of the three pages (docs/protocol.md "Toplantılar": it lives in the address's fragment).
import { createTranslator } from '@yanki/i18n';
import { linkMessages } from '../../src/features/calls/meeting/link/messages.ts';
import { meetingMessages } from '../../src/features/calls/meeting/messages.ts';
import { mediaSkipReason } from '../rig/media.ts';
import { textsOf } from './chat.ts';
import {
  copiedText,
  decodesVideo,
  expect,
  hearsAudio,
  joinPastCheck,
  liveKitParticipants,
  MEDIA_WAIT,
  meetingWindow,
  receivedFrom,
  sidsByIdentity,
  test,
  turnCameraOn,
  watchMedia,
  watchSecret,
} from './meetings.ts';
import { PEOPLE_E } from './people.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

test('a meeting by link: started, copied, opened signed in and signed out; video decoded; secret sent nowhere', async ({
  person,
  guest,
}) => {
  test.setTimeout(300_000);
  const [creatorOrdinal, openerOrdinal, laterOrdinal] = PEOPLE_E.link;
  const [ada, can] = await Promise.all([
    person(creatorOrdinal, { node: 'media' }),
    person(openerOrdinal, { node: 'media' }),
  ]);
  const cem = await guest(laterOrdinal, { signedOut: true });
  const t = textsOf(ada);
  const tm = createTranslator(meetingMessages, ada.locale);
  const tl = createTranslator(linkMessages, ada.locale);
  for (const someone of [ada, can]) await watchMedia(someone.context);

  // From here on, everything the three pages send or print, watched for the secret.
  const known: { secret?: string } = {};
  const watched = [ada.page, can.page, cem.page].map((page) =>
    watchSecret(page, () => known.secret),
  );

  // Ada starts a meeting from the new-chat page (P43 a).
  await ada.page.getByRole('button', { name: t.sidebar('newChat') }).click();
  await ada.page.getByRole('button', { name: t.people('startMeeting') }).click();
  const create = ada.page.getByRole('dialog', { name: tl('createTitle') });
  await expect(create).toBeVisible({ timeout: MEDIA_WAIT });
  await create.getByRole('textbox', { name: tl('createName') }).fill('Haftalık plan');
  const created = ada.page.waitForResponse(
    (response) =>
      response.request().method() === 'POST' &&
      new URL(response.url()).pathname === '/api/v1/meetings',
  );
  await create.locator('[data-meeting-create]').click();
  const createResponse = await created;
  expect(createResponse.status()).toBe(201);
  const callId = ((await createResponse.json()) as { call: { id: string } }).call.id;

  // Past the check; the meeting's views; the link copied from the window.
  await joinPastCheck(ada.page, t);
  const adaWindow = meetingWindow(ada.page, t, 'Haftalık plan');
  await expect(adaWindow.locator('[data-meeting]')).toBeVisible({ timeout: MEDIA_WAIT });
  await adaWindow.getByRole('button', { name: tm('copyLink') }).click();
  await expect(adaWindow.locator('[data-meeting-notice]')).toHaveText(tm('linkCopied'));
  const link = await copiedText(ada.page);
  if (link === undefined) throw new Error('the window copied no link');
  const address = new URL(link);
  expect(address.origin).toBe(new URL(ada.page.url()).origin);
  expect(address.pathname).toBe(`/meet/${callId}`);
  known.secret = address.hash.slice(1);
  expect(known.secret).toMatch(/^[\w-]{43}$/);

  // Can opens the link (as a mail would open it, in this tab) and joins past the check.
  await can.page.goto(link);
  // He reloads on the check first: it comes back, with the seat, and the meeting gets no microphone
  // of him (LiveKit's own list, and Ada's page) until he joins.
  const check = can.page.locator('[data-call-window="check"]');
  const canJoin = check.getByRole('button', { name: t.callRoom('checkJoin'), exact: true });
  const checkMicrophone = check.getByRole('button', {
    name: t.callKit('microphone'),
    exact: true,
  });
  await expect(checkMicrophone).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
  const oldSid = (await sidsByIdentity(callId)).get(can.userId);
  await can.page.reload();
  await expect(canJoin).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(checkMicrophone).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
  const sources = async (): Promise<string[] | null> => {
    const seat = (await liveKitParticipants(callId)).find((p) => p.identity === can.userId);
    return seat === undefined || seat.sid === oldSid
      ? null
      : seat.tracks.map((track) => track.source);
  };
  await expect.poll(sources, { timeout: MEDIA_WAIT, message: 'he is connected again' }).toEqual([]);
  await can.page.waitForTimeout(3_000);
  expect(await sources(), 'nothing published before Join').toEqual([]);
  expect((await receivedFrom(ada.page, callId, can.userId)).audioBytes).toBe(0);
  await expect(canJoin).toBeVisible();
  await joinPastCheck(can.page, t);
  await hearsAudio(ada.page, callId, can.userId, 'Ada hears Can once he joined');
  const canWindow = meetingWindow(can.page, t, 'Haftalık plan');
  await expect(canWindow.locator('[data-meeting]')).toBeVisible({ timeout: MEDIA_WAIT });

  // Cem opens it signed out: the sign-in page, and the link waits in the tab, not in the address.
  await cem.page.goto(link);
  await expect(cem.page).toHaveURL(/\/signin/, { timeout: MEDIA_WAIT });
  await expect(cem.page.getByRole('heading', { name: t.auth('title') })).toBeVisible();
  const returnTo = new URL(cem.page.url()).searchParams.get('redirect') ?? '/';
  await cem.signIn(returnTo);
  await joinPastCheck(cem.page, t);
  const cemWindow = meetingWindow(cem.page, t, 'Haftalık plan');
  await expect(cemWindow.locator('[data-meeting]')).toBeVisible({ timeout: MEDIA_WAIT });

  // Cameras on; each page decodes the other two (statistics, not elements).
  for (const window of [adaWindow, canWindow, cemWindow]) await turnCameraOn(window, t);
  const people = [
    { page: ada.page, id: ada.userId },
    { page: can.page, id: can.userId },
    { page: cem.page, id: cem.userId },
  ];
  for (const viewer of people)
    for (const sender of people)
      if (sender !== viewer)
        await decodesVideo(viewer.page, callId, sender.id, {
          message: `${viewer.id} decodes ${sender.id}`,
        });

  // The people panel says who is host, on the host's page and on a guest's.
  for (const window of [adaWindow, cemWindow]) {
    await window.getByRole('button', { name: tm('peopleCount', { count: 3 }) }).click();
    const panel = window.locator('[data-meeting-people]');
    await expect(panel.locator(`[data-meeting-person="${ada.userId}"]`)).toContainText(
      tm('roleHost'),
      { timeout: MEDIA_WAIT },
    );
    for (const other of [can.userId, cem.userId])
      await expect(panel.locator(`[data-meeting-person="${other}"]`)).not.toContainText(
        tm('roleHost'),
      );
  }

  // The secret went nowhere: no request line, socket address, console line or history entry.
  for (const watch of watched) await watch.history();
  expect(
    watched.flatMap((watch) => watch.carried),
    'nothing carried the secret',
  ).toEqual([]);
});
