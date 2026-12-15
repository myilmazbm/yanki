// Flow E2 (flows.md, m5-e2e-meetings): sharing a screen in a meeting, against the real media
// server. The sharer shares the page's own tab (the share browser accepts only the calling tab,
// with `SHARE_THIS_TAB_KEY` set; no screen of this machine, no question on screen); the others see
// the large tile and decode it at its size; a second person, who joined while the share ran, has
// their share refused with the sentence that exists; the browser's own "stop sharing" ends it;
// shared again, it is decoded again. The longest request line of a join through the node's proxy
// with the share running is measured (docs/m5-measurements.md). The second and third tests are the
// share after a cut of the sharer's connection: a short one (the signal lost, the media flowing: the
// library resumes, E2a) and one that reaches the media (the library's full reconnect, E2b: a known
// defect, pinned with `test.fail`; its comment says why).
import type { Locator } from '@playwright/test';
import { createTranslator } from '@yanki/i18n';
import { meetingMessages } from '../../src/features/calls/meeting/messages.ts';
import { mediaSkipReason } from '../rig/media.ts';
import { textsOf } from './chat.ts';
import {
  createMeeting,
  decodesVideo,
  deviceRequests,
  endCaptureLikeTheBrowser,
  expect,
  inbound,
  joinByLink,
  linkOf,
  liveKitParticipants,
  MEDIA_WAIT,
  mediaSockets,
  SHARE_THIS_TAB_KEY,
  sidsByIdentity,
  test,
  watchMedia,
} from './meetings.ts';
import { PEOPLE_E } from './people.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

const TITLE = 'Ekran paylaşımı';

test('sharing a screen: seen large and decoded, a second share refused, stopped by the browser, shared again', async ({
  person,
  guest,
}) => {
  test.setTimeout(300_000);
  const [sharerOrdinal, secondOrdinal, watcherOrdinal] = PEOPLE_E.share;
  const [ece, fuat] = await Promise.all([
    guest(sharerOrdinal, { browser: 'share' }),
    guest(secondOrdinal, { browser: 'share' }),
  ]);
  const gul = await person(watcherOrdinal, { node: 'media' });
  await watchMedia(gul.context);
  const t = textsOf(gul);
  const tm = createTranslator(meetingMessages, gul.locale);
  const lines = [ece.page, fuat.page, gul.page].map((page) => mediaSockets(page));

  const call = await createMeeting(ece.api, { title: TITLE });
  const link = linkOf(new URL(gul.page.url()).origin, call);
  const eceWindow = await joinByLink(ece.page, t, link, TITLE);
  const gulWindow = await joinByLink(gul.page, t, link, TITLE);

  // Ece shares this tab (the flows' switch; the share browser accepts nothing else).
  for (const page of [ece.page, fuat.page])
    await page.evaluate((key) => {
      localStorage.setItem(key, '1');
    }, SHARE_THIS_TAB_KEY);
  const share = eceWindow.getByRole('button', { name: t.callKit('screenShare'), exact: true });
  await share.click();
  const sharing = eceWindow.locator('[data-meeting-sharing]');
  await expect(sharing).toContainText(tm('sharingBrowser'), { timeout: MEDIA_WAIT });
  await expect(share).toHaveAttribute('aria-pressed', 'true');

  // Fuat joins while the share runs (his join's request line is one of a share's meeting).
  const fuatWindow = await joinByLink(fuat.page, t, link, TITLE);

  // The others see the large tile and decode the share at its size (Ece's camera stays off: the
  // only video of hers is the screen).
  const screenTile = `[data-call-tile="${ece.userId}:screen"]`;
  for (const [page, window] of [
    [gul.page, gulWindow],
    [fuat.page, fuatWindow],
  ] as const) {
    const tile = window.locator(screenTile);
    await expect(tile).toBeVisible({ timeout: MEDIA_WAIT });
    const box = await tile.boundingBox();
    if (box === null) throw new Error('the screen tile has no box');
    // The large place: most of the window's width.
    expect(box.width).toBeGreaterThan(600);
    const width = await decodesVideo(page, call.id, ece.userId, {
      minWidth: Math.min(box.width, 1280) / 2,
      message: 'decodes the shared screen at the large tile’s size',
    });
    const seen = `decoded ${String(width)} px wide in a tile ${String(Math.round(box.width))} px wide`;
    test.info().annotations.push({ type: 'shared screen', description: seen });
    console.info(`[e2e] E2: the shared screen ${seen}`);
  }
  const held = await liveKitParticipants(call.id);
  expect(
    held.find((p) => p.identity === ece.userId)?.tracks.map((track) => track.source),
  ).toContainEqual(expect.stringMatching(/SCREEN_SHARE|3/));

  // Fuat's share is refused while Ece shares, with the sentence that exists; nothing is captured.
  const fuatShare = fuatWindow.getByRole('button', { name: t.callKit('screenShare'), exact: true });
  await expect(fuatShare).toHaveAttribute('aria-disabled', 'true');
  await expect(fuatShare).toHaveAccessibleDescription(
    tm('shareBusyOther', { name: ece.displayName }),
  );
  // A press on it (aria-disabled: Playwright would wait for it to be enabled).
  await fuatShare.click({ force: true });
  await expect(fuatWindow.locator('[data-meeting-sharing]')).toHaveCount(0);
  expect((await deviceRequests(fuat.page)).displayMedia).toBe(0);

  // The browser's own "stop sharing" ends it, for everyone.
  expect(await endCaptureLikeTheBrowser(ece.page)).toBe(1);
  await expect(sharing).toHaveCount(0, { timeout: MEDIA_WAIT });
  await expect(eceWindow.locator('[data-meeting-notice]')).toHaveText(tm('shareEnded'));
  await expect(gulWindow.locator(screenTile)).toHaveCount(0, { timeout: MEDIA_WAIT });
  await expect
    .poll(
      async () =>
        (await liveKitParticipants(call.id))
          .find((p) => p.identity === ece.userId)
          ?.tracks.filter((track) => /SCREEN_SHARE|3/.test(track.source)).length,
      { timeout: MEDIA_WAIT },
    )
    .toBe(0);
  await expect(fuatShare).not.toHaveAttribute('aria-disabled', 'true');

  // Shared again: the others decode it again.
  await share.click();
  await expect(sharing).toContainText(tm('sharingBrowser'), { timeout: MEDIA_WAIT });
  await decodesVideo(gul.page, call.id, ece.userId, { message: 'decodes the second share' });

  // The longest request line of a join through the proxy, the share running (limit 8 kB).
  const longest = Math.max(...lines.map((line) => line.longestLine()));
  expect(longest).toBeGreaterThan(0);
  expect(longest).toBeLessThan(8192);
  test.info().annotations.push({
    type: 'media request line',
    description: `${String(longest)} bytes, the longest of a share's meeting (limit 8192)`,
  });
  console.info(`[e2e] E2: longest media request line ${String(longest)} bytes`);
});

// The share after a short cut (E2a): the signal is lost (the app's socket, the media signal socket,
// HTTP) while the peer connections stay up, as in an ordinary brief drop. The library resumes the
// same session (`reconnect=1`) and makes no fresh join; LiveKit keeps the same participant; the
// share is decoded after the connection returns, and the sharer pressed nothing.
test('sharing a screen: the share survives a short cut of the sharer’s signal (the library resumes)', async ({
  person,
  guest,
}) => {
  test.setTimeout(240_000);
  const [sharerOrdinal, , watcherOrdinal] = PEOPLE_E.share;
  const ece = await guest(sharerOrdinal, { browser: 'share', cuttable: true });
  const gul = await person(watcherOrdinal, { node: 'media' });
  await watchMedia(gul.context);
  const t = textsOf(gul);
  const tm = createTranslator(meetingMessages, gul.locale);
  const call = await createMeeting(ece.api, { title: TITLE });
  const link = linkOf(new URL(gul.page.url()).origin, call);
  const eceWindow = await joinByLink(ece.page, t, link, TITLE);
  await joinByLink(gul.page, t, link, TITLE);
  await ece.page.evaluate((key) => {
    localStorage.setItem(key, '1');
  }, SHARE_THIS_TAB_KEY);
  await eceWindow.getByRole('button', { name: t.callKit('screenShare'), exact: true }).click();
  const sharing = eceWindow.locator('[data-meeting-sharing]');
  await expect(sharing).toContainText(tm('sharingBrowser'), { timeout: MEDIA_WAIT });
  await decodesVideo(gul.page, call.id, ece.userId, { message: 'decodes the share' });

  const before = (await sidsByIdentity(call.id)).get(ece.userId) ?? '';
  expect(before).not.toBe('');
  await ece.cut({ keepPeerConnections: true });
  await expect
    .poll(() => ece.refusedWhileCut().resumes, {
      timeout: MEDIA_WAIT,
      message: 'the library tries to resume its session while cut off',
    })
    .toBeGreaterThan(0);

  await ece.restore();
  await expect
    .poll(() => ece.openedAfterCut().resumes, {
      timeout: MEDIA_WAIT,
      message: 'the library resumes its session after the cut',
    })
    .toBeGreaterThan(0);
  await decodesVideo(gul.page, call.id, ece.userId, {
    message: 'decodes the share after the cut',
  });
  // The same session throughout: no fresh join, the same participant on LiveKit.
  expect(ece.refusedWhileCut().joins).toBe(0);
  expect(ece.openedAfterCut().joins).toBe(0);
  expect((await sidsByIdentity(call.id)).get(ece.userId)).toBe(before);
  await expect(sharing).toContainText(tm('sharingBrowser'));
});

// The share after a cut that reaches the media (E2b): a known defect is pinned here (`test.fail`).
// A cut that reaches WebRTC can only be made on this machine by closing the page's peer connections
// (the browser's offline switch does not reach UDP; nothing may touch the firewall). The library
// then cannot resume the media and makes its full reconnect while its signal connection is up
// again, which first sends a leave for the session the seat holds; the server takes that session's
// departure as the person leaving (docs/protocol.md, "Durum makinesi": this seat's LiveKit session
// left -> LEFT), the rejoined connection has no seat, and the sharer is out of the meeting: the
// share never comes back. Reported to the lead (m5-e2e-meetings); the repair is the lead's decision.
// Only the last step may fail: a step before the connection returns that fails ends the test
// without an error, which `test.fail` reports as "expected to fail, but passed" (red), so a broken
// setup is never taken for the known defect. When the defect is repaired this test passes (red as
// well) and `test.fail` must go.
test('sharing a screen: the share comes back by itself after the sharer’s connection is cut and returns', async ({
  person,
  guest,
}) => {
  test.fail(
    true,
    'known defect: a full reconnect of the media library ends the seat (m5-e2e-meetings)',
  );
  test.setTimeout(240_000);
  const [, sharerOrdinal, watcherOrdinal] = PEOPLE_E.share;
  const fuat = await guest(sharerOrdinal, { browser: 'share', cuttable: true });
  const gul = await person(watcherOrdinal, { node: 'media' });
  await watchMedia(gul.context);
  const t = textsOf(gul);
  const tm = createTranslator(meetingMessages, gul.locale);
  let call: { readonly id: string } | undefined;
  let sharing: Locator | undefined;
  try {
    const created = await createMeeting(fuat.api, { title: TITLE });
    call = created;
    const link = linkOf(new URL(gul.page.url()).origin, created);
    const fuatWindow = await joinByLink(fuat.page, t, link, TITLE);
    await joinByLink(gul.page, t, link, TITLE);
    await fuat.page.evaluate((key) => {
      localStorage.setItem(key, '1');
    }, SHARE_THIS_TAB_KEY);
    await fuatWindow.getByRole('button', { name: t.callKit('screenShare'), exact: true }).click();
    sharing = fuatWindow.locator('[data-meeting-sharing]');
    await expect(sharing).toContainText(tm('sharingBrowser'), { timeout: MEDIA_WAIT });
    await decodesVideo(gul.page, created.id, fuat.userId, { message: 'decodes the share' });

    // Fuat's connection is cut: the share stops reaching Gül.
    const before = (await sidsByIdentity(created.id)).get(fuat.userId) ?? '';
    await fuat.cut();
    let last = -1;
    await expect
      .poll(
        async () => {
          const frames = (await inbound(gul.page))
            .filter((s) => s.kind === 'video' && s.participantSid === before)
            .reduce((sum, s) => sum + s.frames, 0);
          const still = frames === last;
          last = frames;
          return still;
        },
        { timeout: MEDIA_WAIT, message: 'the share stops reaching Gül while Fuat is cut off' },
      )
      .toBe(true);
    // Cut off until the window says it is reconnecting and the library has tried to reconnect (it
    // tries to resume first; its full reconnect, with the leave that ends the seat, comes once the
    // signal is back and the closed peer connections cannot be resumed).
    await expect(fuatWindow.getByText(t.callRoom('reconnecting'))).toBeVisible({
      timeout: MEDIA_WAIT,
    });
    await expect
      .poll(
        () => {
          const tried = fuat.refusedWhileCut();
          return tried.resumes + tried.joins;
        },
        { timeout: MEDIA_WAIT, message: 'the library tries to reconnect while cut off' },
      )
      .toBeGreaterThan(0);
  } catch (error) {
    const text = (error instanceof Error ? error.message : String(error)).split('\n')[0] ?? '';
    test.info().annotations.push({ type: 'setup failed before the cut ended', description: text });
    console.error(`[e2e] E2b: a step before the connection returned failed: ${text}`);
    return;
  }

  // The connection returns: the share comes back by itself (Fuat presses nothing).
  await fuat.restore();
  await decodesVideo(gul.page, call.id, fuat.userId, {
    message: 'decodes the share again after the cut',
  });
  await expect(sharing).toContainText(tm('sharingBrowser'));
});
