// Flow E3 (flows.md, m5-e2e-meetings): the host's controls against the real media server. The host
// mutes a person: the media server holds that person's microphone muted, the person's own page shows
// it off, and the host's page stops hearing them (the audio energy it receives stops rising). The
// host makes the person co-host (the server holds the role; their page, its people list closed, is
// told within seconds and offers the host's controls by itself: the media server carries the change
// to their page as their participant's metadata and the page reads the person's list of calls once,
// P50, P53)
// and unmakes them (told, the controls go). The host
// removes a third person: that person reads that the host removed them, the last token the node gave
// them is refused by the media server itself (tried with the page's own media library), and
// joining again by the link is refused with its sentence.
import { createTranslator } from '@yanki/i18n';
import type { Locator, Request } from '@playwright/test';
import { linkMessages } from '../../src/features/calls/meeting/link/messages.ts';
import { meetingMessages } from '../../src/features/calls/meeting/messages.ts';
import { mediaSkipReason } from '../rig/media.ts';
import { textsOf } from './chat.ts';
import { callNote } from './calls-real.ts';
import {
  createMeeting,
  expect,
  hearsAudio,
  joinByLink,
  keepPairs,
  linkOf,
  liveKitParticipants,
  MEDIA_WAIT,
  receivedFrom,
  seats,
  test,
  tryPairInPage,
  watchMedia,
} from './meetings.ts';
import { PEOPLE_E } from './people.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

const TITLE = 'Sahip denetimleri';
/** A role change reaches the person's page within a few seconds (the media server's signal, one list read). */
const ROLE_WAIT = 10_000;

test("the host's controls: mute heard, co-host made and unmade, removal refused by the media server", async ({
  person,
}) => {
  test.setTimeout(300_000);
  const [hande, ipek, jale] = await Promise.all(
    PEOPLE_E.host.map((ordinal) => person(ordinal, { node: 'media' })),
  );
  if (hande === undefined || ipek === undefined || jale === undefined)
    throw new Error('three people');
  for (const someone of [hande, ipek, jale]) await watchMedia(someone.context);
  const t = textsOf(hande);
  const tm = createTranslator(meetingMessages, hande.locale);
  const tl = createTranslator(linkMessages, hande.locale);
  const jalePairs = keepPairs(jale.page);

  const call = await createMeeting(hande.api, { title: TITLE });
  const link = linkOf(new URL(hande.page.url()).origin, call);
  const handeWindow = await joinByLink(hande.page, t, link, TITLE);
  // İpek's page's reads, from before she joins: of the call with its people (`GET /api/v1/calls/{id}`)
  // and of her list of calls (`GET /api/v1/calls`: after the page's Welcome, after each media session
  // of hers connected, and for each role signal, P53). None for what does not concern her (P50).
  const callRead = new RegExp(`/api/v1/calls/${call.id}$`, 'i');
  let ipekReads = 0;
  let ipekLists = 0;
  const countRead = (request: Request): void => {
    if (request.method() !== 'GET') return;
    const path = new URL(request.url()).pathname;
    if (callRead.test(path)) ipekReads += 1;
    else if (path === '/api/v1/calls') ipekLists += 1;
  };
  ipek.page.on('request', countRead);
  const ipekWindow = await joinByLink(ipek.page, t, link, TITLE);
  await joinByLink(jale.page, t, link, TITLE);

  /** The host's tile menu for `name` in `window`, opened. */
  const menuOf = async (window: Locator, id: string, name: string): Promise<Locator> => {
    await window
      .locator(`[data-call-tile="${id}"]`)
      .getByRole('button', { name: tm('tileActions', { name }) })
      .click();
    return window.page().getByRole('menu');
  };
  const notice = handeWindow.locator('[data-meeting-notice]');

  // Mute: İpek is heard first, then the host mutes her.
  const ipekMic = ipekWindow.getByRole('button', { name: t.callKit('microphone'), exact: true });
  await expect(ipekMic).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
  await hearsAudio(hande.page, call.id, ipek.userId, 'the host hears İpek');
  await (
    await menuOf(handeWindow, ipek.userId, ipek.displayName)
  )
    .getByRole('menuitem', { name: tm('mute') })
    .click();
  await expect(notice).toHaveText(tm('mutedDone', { name: ipek.displayName }), {
    timeout: MEDIA_WAIT,
  });
  // The media server holds her microphone muted; her page says it is off.
  await expect
    .poll(
      async () =>
        (await liveKitParticipants(call.id))
          .find((p) => p.identity === ipek.userId)
          ?.tracks.filter((track) => /MICROPHONE|2/.test(track.source))
          .every((track) => track.muted),
      { timeout: MEDIA_WAIT, message: 'LiveKit holds İpek’s microphone muted' },
    )
    .toBe(true);
  await expect(ipekMic).toHaveAttribute('aria-pressed', 'false', { timeout: MEDIA_WAIT });
  // The host stops hearing her: the audio energy received from her stops rising.
  let energy = -1;
  await expect
    .poll(
      async () => {
        const now = (await receivedFrom(hande.page, call.id, ipek.userId)).energy;
        const still = now === energy;
        energy = now;
        return still;
      },
      { timeout: MEDIA_WAIT, message: 'İpek is no longer heard by the host' },
    )
    .toBe(true);

  // P50: nothing that does not concern İpek made her page read the call (the joins, the mute); her
  // list was read after the page's Welcome and once when her media session connected (P53).
  const readsBefore = ipekReads;
  const listsBefore = ipekLists;
  expect(readsBefore, "İpek's page read the call for others' joins or the mute").toBe(0);
  expect(listsBefore, "İpek's list reads: the Welcome's and her media session's").toBe(2);

  // Co-host: made, İpek's page (its people list closed) is told and offers the host's controls on
  // Jale's tile by itself; then unmade: told, and the controls go. The media server's signal (her
  // participant's metadata) makes her page read the call once per change (P50).
  const ipekNotice = ipekWindow.locator('[data-meeting-notice]');
  const ipekPanel = ipekWindow.locator('[data-meeting-people]');
  await expect(ipekPanel).toHaveCount(0);
  const make = (await menuOf(handeWindow, ipek.userId, ipek.displayName)).getByRole('menuitem', {
    name: tm('makeCohost'),
  });
  await expect(make).toBeVisible({ timeout: MEDIA_WAIT });
  const madeAt = Date.now();
  await make.click();
  await expect(notice).toHaveText(tm('cohostDone', { name: ipek.displayName }), {
    timeout: MEDIA_WAIT,
  });
  await expect(ipekNotice).toHaveText(tm('madeCohost'), { timeout: ROLE_WAIT });
  const toldIn = Date.now() - madeAt;
  await expect(async () => {
    const menu = await menuOf(ipekWindow, jale.userId, jale.displayName);
    try {
      await expect(menu.getByRole('menuitem', { name: tm('remove') })).toBeVisible({
        timeout: 2_000,
      });
    } finally {
      await ipek.page.keyboard.press('Escape');
    }
  }).toPass({ timeout: ROLE_WAIT });
  const controlsIn = Date.now() - madeAt;
  expect(
    (await seats(hande.api, call.id)).participants?.find((p) => p.userId === ipek.userId)?.role,
  ).toBe('cohost');

  const openedAt = Date.now();
  const unmake = (await menuOf(handeWindow, ipek.userId, ipek.displayName)).getByRole('menuitem', {
    name: tm('unmakeCohost'),
  });
  await expect(unmake).toBeVisible({ timeout: MEDIA_WAIT });
  // The clock starts at the press, not while the host's menu still catches up.
  const menuIn = Date.now() - openedAt;
  const unmadeAt = Date.now();
  await unmake.click();
  await expect(notice).toHaveText(tm('cohostUndone', { name: ipek.displayName }), {
    timeout: MEDIA_WAIT,
  });
  await expect(ipekNotice).toHaveText(tm('unmadeCohost'), { timeout: ROLE_WAIT });
  const untoldIn = Date.now() - unmadeAt;
  await expect(async () => {
    const menu = await menuOf(ipekWindow, jale.userId, jale.displayName);
    try {
      await expect(menu.getByRole('menuitem', { name: tm('pin') })).toBeVisible({ timeout: 2_000 });
      await expect(menu.getByRole('menuitem', { name: tm('remove') })).toHaveCount(0);
    } finally {
      await ipek.page.keyboard.press('Escape');
    }
  }).toPass({ timeout: ROLE_WAIT });
  const goneIn = Date.now() - unmadeAt;
  expect(
    (await seats(hande.api, call.id)).participants?.find((p) => p.userId === ipek.userId)?.role,
  ).toBe('participant');
  await expect(ipekPanel).toHaveCount(0);
  // One list read per change (made, unmade), and the people list's one read for the host's controls
  // while she held them (the meeting view reads the people when it may act on them).
  const roleReads = ipekReads - readsBefore;
  const roleLists = ipekLists - listsBefore;
  // The notices are the product's times; the controls' times include this flow's own menu checks
  // (its retries of up to 2 s), so they bound the product's from above.
  console.info(
    `[e2e] E3: co-host told in ${toldIn.toString()} ms (controls checked by ${controlsIn.toString()} ms), the host's menu offered the way back in ${menuIn.toString()} ms, unmade told in ${untoldIn.toString()} ms (controls gone, checked by ${goneIn.toString()} ms); İpek's page read her list ${roleLists.toString()} times and the call ${roleReads.toString()} times for it; before (joins, mute): the list ${listsBefore.toString()} times, the call ${readsBefore.toString()} times`,
  );
  expect(roleLists, "İpek's list reads: one per role change").toBe(2);
  expect(roleReads, "İpek's call reads: the people list's one for the host's controls").toBe(1);

  // Remove: confirmed once; Jale reads that the host removed her.
  const readsAfterRole = ipekReads;
  const listsAfterRole = ipekLists;
  const lastPair = jalePairs.last();
  if (lastPair === undefined) throw new Error('the node gave Jale no media pair');
  await (
    await menuOf(handeWindow, jale.userId, jale.displayName)
  )
    .getByRole('menuitem', { name: tm('remove') })
    .click();
  await hande.page.locator('[data-meeting-remove-confirm]').click();
  await expect(notice).toHaveText(tm('removedDone', { name: jale.displayName }), {
    timeout: MEDIA_WAIT,
  });
  // The note itself, not the polite announcer's copy of the same sentence (kept for seven seconds).
  await expect(callNote(jale.page, t, t.calls('outRemoved'))).toBeVisible({ timeout: MEDIA_WAIT });
  await expect
    .poll(async () => (await liveKitParticipants(call.id)).map((p) => p.identity), {
      timeout: MEDIA_WAIT,
    })
    .not.toContain(jale.userId);

  // Her last token is refused by the media server itself (the page's own library, not the app).
  expect(jalePairs.last(), 'no new pair after the removal').toBe(lastPair);
  // In a fresh tab of hers: the window's page still holds the call's own media session.
  const fresh = await jale.newTab('/');
  const tried = await tryPairInPage(fresh, lastPair);
  await fresh.close();
  console.info(`[e2e] E3: the removed person's last token: ${JSON.stringify(tried)}`);
  // 401 from the media server (the library names it ServerUnreachable on the v1 path).
  expect(tried).toMatchObject({ connect: 'refused', status: 401 });
  expect((await liveKitParticipants(call.id)).map((p) => p.identity)).not.toContain(jale.userId);

  // Joining again by the link is refused, with its sentence.
  await jale.page.goto(link);
  await expect(jale.page.locator('[data-meeting-link-problem]')).toHaveText(tl('linkRemoved'), {
    timeout: MEDIA_WAIT,
  });
  await expect(jale.page.locator('[data-call-window]')).toHaveCount(0);
  ipek.page.off('request', countRead);
  console.info(
    `[e2e] E3: İpek's page read the call ${(ipekReads - readsAfterRole).toString()} times and her list ${(ipekLists - listsAfterRole).toString()} times while Jale was removed and tried again; ${ipekReads.toString()} and ${ipekLists.toString()} in the whole flow`,
  );
  expect(ipekReads - readsAfterRole, "İpek's page read the call for another's removal").toBe(0);
  expect(ipekLists - listsAfterRole, "İpek's page read her list for another's removal").toBe(0);
});
