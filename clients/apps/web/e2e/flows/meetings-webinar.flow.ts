// Flow E4 (flows.md, m5-e2e-meetings): a webinar against the real media server. A viewer joins with
// no microphone, camera or share control and no device opened; the media server itself refuses a
// publish from a viewer's token (a second viewer's token, tried with the page's own media library
// after making the library believe it may publish: its own check is the client's; LiveKit's own log
// shows the refusal, which the library cannot tell from a transport that never came up); a promotion
// brings the controls and the person is heard; a demotion sends them back to watching through the
// real path (dropped from the room, "reconnecting", a viewer's pair), and the token the node gave
// them before the demotion is refused by the media server; twice, with a promotion between.
import { randomUUID } from 'node:crypto';
import { createTranslator } from '@yanki/i18n';
import type { Locator } from '@playwright/test';
import { meetingMessages } from '../../src/features/calls/meeting/messages.ts';
import { mediaSkipReason } from '../rig/media.ts';
import { textsOf } from './chat.ts';
import {
  createMeeting,
  deviceRequests,
  expect,
  hearsAudio,
  identityOf,
  joinByLink,
  keepPairs,
  linkOf,
  liveKitLogged,
  liveKitParticipants,
  MEDIA_WAIT,
  mediaSockets,
  meetingWindow,
  outboundBytes,
  receivedFrom,
  seats,
  test,
  tryPairInPage,
  watchMedia,
} from './meetings.ts';
import type { MediaPair } from './meetings.ts';
import { PEOPLE_E } from './people.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

const TITLE = 'Webinar';

test('a webinar: a viewer without controls or devices, publish refused by the media server, promoted and demoted twice', async ({
  person,
}) => {
  test.setTimeout(360_000);
  const [hostOrdinal, viewerOrdinal, otherOrdinal] = PEOPLE_E.webinar;
  const [kaan, lale, mert] = await Promise.all(
    [hostOrdinal, viewerOrdinal, otherOrdinal].map((ordinal) => person(ordinal, { node: 'media' })),
  );
  if (kaan === undefined || lale === undefined || mert === undefined)
    throw new Error('three people');
  for (const someone of [kaan, lale, mert]) await watchMedia(someone.context);
  const t = textsOf(kaan);
  const tm = createTranslator(meetingMessages, kaan.locale);
  const lalePairs = keepPairs(lale.page);
  const laleSockets = mediaSockets(lale.page);

  const call = await createMeeting(kaan.api, { title: TITLE, webinar: true });
  expect(call.webinar).toBe(true);
  const link = linkOf(new URL(kaan.page.url()).origin, call);
  const kaanWindow = await joinByLink(kaan.page, t, link, TITLE);
  // The check before joining says she joins as a viewer and offers no device.
  await lale.page.goto(link);
  const check = lale.page.locator('[data-call-window="check"]');
  await expect(check.locator('[data-call-viewer]')).toHaveText(t.callRoom('viewerNote'), {
    timeout: MEDIA_WAIT,
  });
  for (const name of [t.callKit('microphone'), t.callKit('camera')])
    await expect(check.getByRole('button', { name, exact: true })).toHaveCount(0);
  await check.getByRole('button', { name: t.callRoom('checkJoin'), exact: true }).click();
  const laleWindow = meetingWindow(lale.page, t, TITLE);
  await expect(laleWindow.locator('[data-meeting]')).toBeVisible({ timeout: MEDIA_WAIT });

  const controls = (window: Locator) => ({
    microphone: window.getByRole('button', { name: t.callKit('microphone'), exact: true }),
    camera: window.getByRole('button', { name: t.callKit('camera'), exact: true }),
    share: window.getByRole('button', { name: t.callKit('screenShare'), exact: true }),
  });
  const lale$ = controls(laleWindow);

  /** Lale watches: no control in the window, and LiveKit holds her as a viewer. */
  const watching = async (): Promise<void> => {
    for (const control of Object.values(lale$)) await expect(control).toHaveCount(0);
    await expect
      .poll(
        async () =>
          (await liveKitParticipants(call.id)).find((p) => p.identity === lale.userId)?.canPublish,
        { timeout: MEDIA_WAIT, message: 'LiveKit holds Lale as a viewer' },
      )
      .toBe(false);
  };

  // A viewer joins: no microphone, camera or share control, and no device was ever opened.
  await watching();
  expect(await deviceRequests(lale.page)).toEqual({ userMedia: 0, displayMedia: 0 });
  expect(await outboundBytes(lale.page)).toEqual({ audio: 0, video: 0 });

  // The media server itself refuses a publish from a viewer's token (Mert's, from the node's join;
  // tried in his page with the page's own library, not through the product's interface).
  const joined = await mert.api.post<{ call: { seat?: { role?: string } }; media: MediaPair }>(
    `/api/v1/calls/${call.id}/join`,
    { requestId: randomUUID(), secret: call.secret },
  );
  expect(joined.call.seat?.role).toBe('viewer');
  const forged = await tryPairInPage(mert.page, joined.media, { publish: true });
  console.info(`[e2e] E4: a viewer's publish: ${JSON.stringify(forged)}`);
  expect(forged).toMatchObject({ connect: 'connected', publish: 'publish-refused' });
  expect(forged.publishStatus, 'not the library’s own permission check').not.toBe(403);
  // The library cannot tell a refusal from a transport that never came up: the media server's own
  // log says it refused the publish for Mert's identity.
  await expect
    .poll(() => liveKitLogged(call.id, identityOf(mert), 'no permission to publish track'), {
      timeout: MEDIA_WAIT,
      message: 'LiveKit logs that it refused the viewer’s publish',
    })
    .toBe(true);
  const mertHeld = (await liveKitParticipants(call.id)).find((p) => p.identity === mert.userId);
  expect(mertHeld?.tracks ?? []).toEqual([]);
  expect((await receivedFrom(kaan.page, call.id, mert.userId)).audioBytes).toBe(0);
  await mert.api.post(`/api/v1/calls/${call.id}/leave`, {});

  const promote = async (): Promise<void> => {
    await kaanWindow.getByRole('button', { name: tm('peopleCount', { count: 2 }) }).click();
    const row = kaanWindow.locator(`[data-meeting-people] [data-meeting-person="${lale.userId}"]`);
    await row.getByRole('button', { name: tm('tileActions', { name: lale.displayName }) }).click();
    await kaan.page.getByRole('menuitem', { name: tm('makeCohost') }).click();
    await kaanWindow.getByRole('button', { name: tm('closePeople') }).click();
    // On the live connection: the controls come, nothing opens until she turns it on.
    await expect(laleWindow.locator('[data-meeting-notice]')).toHaveText(tm('promoted'), {
      timeout: MEDIA_WAIT,
    });
    await expect(laleWindow.locator('[data-call-viewer]')).toHaveCount(0);
    await expect(lale$.microphone).toHaveAttribute('aria-pressed', 'false');
    // She speaks: the host hears her.
    await lale$.microphone.click();
    await expect(lale$.microphone).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
    await hearsAudio(kaan.page, call.id, lale.userId, 'the host hears the promoted viewer');
  };

  const demote = async (): Promise<void> => {
    const before = lalePairs.last();
    const sockets = laleSockets.opened();
    if (before === undefined) throw new Error('the node gave Lale no pair');
    await kaanWindow.getByRole('button', { name: tm('peopleCount', { count: 2 }) }).click();
    const row = kaanWindow.locator(`[data-meeting-people] [data-meeting-person="${lale.userId}"]`);
    await row.getByRole('button', { name: tm('tileActions', { name: lale.displayName }) }).click();
    // Watches the window for "reconnecting" from now on (it may show for a few milliseconds).
    await lale.page.evaluate((text) => {
      const holder = window as unknown as { __e2eSaw?: boolean };
      holder.__e2eSaw = false;
      const observer = new MutationObserver(() => {
        if (document.body.innerText.includes(text)) {
          holder.__e2eSaw = true;
          observer.disconnect();
        }
      });
      observer.observe(document.body, { subtree: true, childList: true, characterData: true });
    }, t.callRoom('reconnecting'));
    await kaan.page.getByRole('menuitem', { name: tm('unmakeCohostWebinar') }).click();
    await kaanWindow.getByRole('button', { name: tm('closePeople') }).click();
    // The real path (P28): dropped from the room ("reconnecting" is drawn, if only for a moment),
    // and a viewer's pair from the node on a new signal connection.
    await expect
      .poll(
        () => lale.page.evaluate(() => (window as unknown as { __e2eSaw?: boolean }).__e2eSaw),
        {
          timeout: MEDIA_WAIT,
          message: 'the window said it was reconnecting',
        },
      )
      .toBe(true);
    await expect(laleWindow.locator('[data-meeting-notice]')).toHaveText(tm('demoted'), {
      timeout: MEDIA_WAIT,
    });
    await watching();
    expect(lalePairs.last()).not.toBe(before);
    expect(laleSockets.opened()).toBeGreaterThan(sockets);
    expect(
      (await seats(kaan.api, call.id)).participants?.find((p) => p.userId === lale.userId)?.role,
    ).toBe('viewer');
    // The token she had before the demotion is refused by the media server itself.
    const tried = await tryPairInPage(lale.page, before);
    console.info(`[e2e] E4: a demoted person's earlier token: ${JSON.stringify(tried)}`);
    expect(tried).toMatchObject({ connect: 'refused', status: 401 });
  };

  await promote();
  await demote();
  await promote();
  await demote();
});
