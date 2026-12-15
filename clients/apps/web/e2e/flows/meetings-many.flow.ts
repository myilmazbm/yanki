// Flow E5 (flows.md, m5-e2e-meetings): many people, few on screen, against the real media server.
// Eight people in a meeting, seven with their camera on; one of them watches in a small window in
// the speaker view, so their view shows only some of the others. From that page's own statistics:
// it receives video only from the people on screen (the others' video is not subscribed: no bytes
// arrive for it), it keeps hearing all seven, and when the next page of the strip brings others
// into view their video arrives and the video of those who left the view stops. The longest
// request line of a join through the node's proxy in this, the largest meeting, is measured
// (docs/m5-measurements.md).
import type { Page } from '@playwright/test';
import { createTranslator } from '@yanki/i18n';
import { meetingMessages } from '../../src/features/calls/meeting/messages.ts';
import { mediaSkipReason } from '../rig/media.ts';
import { textsOf } from './chat.ts';
import type { Person } from './fixtures.ts';
import {
  createMeeting,
  decodesVideo,
  expect,
  hearsAudio,
  inbound,
  joinByLink,
  linkOf,
  MEDIA_WAIT,
  mediaSockets,
  sidsByIdentity,
  test,
  turnCameraOn,
  watchMedia,
} from './meetings.ts';
import { PEOPLE_E } from './people.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

const TITLE = 'Kalabalık toplantı';

/** The remote camera tiles on `page`'s screen now (their identities). */
async function cameraTilesOnScreen(page: Page): Promise<string[]> {
  return page
    .locator('[data-meeting] [data-call-tile]')
    .evaluateAll((tiles) =>
      tiles
        .map((tile) => tile.getAttribute('data-call-tile') ?? '')
        .filter((key) => key !== '' && key !== 'self' && !key.endsWith(':screen')),
    );
}

/** Video bytes `page` has received so far from each identity in `room`. */
async function videoBytes(
  page: Page,
  room: string,
  ids: readonly string[],
): Promise<Map<string, number>> {
  const sids = await sidsByIdentity(room);
  const seen = await inbound(page);
  return new Map(
    ids.map((id) => [
      id,
      seen
        .filter((s) => s.kind === 'video' && s.participantSid === sids.get(id))
        .reduce((sum, s) => sum + s.bytes, 0),
    ]),
  );
}

test('many people, few on screen: video only from those in view, everyone heard, video when someone comes into view', async ({
  person,
}) => {
  test.setTimeout(420_000);
  const people: Person[] = [];
  for (const ordinal of PEOPLE_E.many) people.push(await person(ordinal, { node: 'media' }));
  const [watcher, ...others] = people;
  if (watcher === undefined) throw new Error('people');
  for (const someone of people) await watchMedia(someone.context);
  const t = textsOf(watcher);
  const tm = createTranslator(meetingMessages, watcher.locale);
  const lines = people.map((someone) => mediaSockets(someone.page));

  const call = await createMeeting(watcher.api, { title: TITLE });
  const link = linkOf(new URL(watcher.page.url()).origin, call);
  const watcherWindow = await joinByLink(watcher.page, t, link, TITLE);
  for (const someone of others) {
    const window = await joinByLink(someone.page, t, link, TITLE);
    await turnCameraOn(window, t);
  }
  const otherIds = others.map((someone) => someone.userId);

  // A small window and the speaker view: one large tile and a strip that holds a few.
  await watcher.page.setViewportSize({ width: 820, height: 620 });
  await watcherWindow.getByRole('button', { name: tm('layoutSpeaker') }).click();
  const pager = watcherWindow.getByRole('button', { name: t.callKit('nextPage') });
  await expect(pager).toBeVisible({ timeout: MEDIA_WAIT });

  /** Who is in view, and the proof from the statistics that only they send video here. */
  const onlyInView = async (): Promise<string[]> => {
    const inView = await cameraTilesOnScreen(watcher.page);
    expect(inView.length).toBeGreaterThan(0);
    expect(inView.length, 'some of the others are out of view').toBeLessThan(otherIds.length);
    const outOfView = otherIds.filter((id) => !inView.includes(id));
    // Everyone in view is decoded.
    for (const id of inView)
      await decodesVideo(watcher.page, call.id, id, { message: `decodes ${id} (in view)` });
    // While those in view send more video, those out of view send none (not subscribed).
    const before = await videoBytes(watcher.page, call.id, otherIds);
    await expect
      .poll(
        async () => {
          const now = await videoBytes(watcher.page, call.id, inView);
          return inView.every((id) => (now.get(id) ?? 0) > (before.get(id) ?? 0) + 50_000);
        },
        { timeout: MEDIA_WAIT, message: 'those in view keep sending video' },
      )
      .toBe(true);
    const after = await videoBytes(watcher.page, call.id, otherIds);
    const receiving = otherIds.filter((id) => (after.get(id) ?? 0) > (before.get(id) ?? 0));
    expect(receiving.sort(), 'video arrives only from those in view').toEqual([...inView].sort());
    for (const id of outOfView) expect(after.get(id), `no video from ${id}`).toBe(before.get(id));
    return inView;
  };

  const first = await onlyInView();
  // Everyone keeps being heard, in view or not.
  for (const id of otherIds) await hearsAudio(watcher.page, call.id, id, `hears ${id}`);

  // The next page of the strip brings others into view: their video arrives, the others' stops.
  await pager.click();
  await expect
    .poll(async () => (await cameraTilesOnScreen(watcher.page)).join(' '), { timeout: MEDIA_WAIT })
    .not.toBe(first.join(' '));
  const second = await onlyInView();
  expect(second.some((id) => !first.includes(id))).toBe(true);
  test.info().annotations.push({
    type: 'in view',
    description: `${String(first.length)} then ${String(second.length)} of ${String(otherIds.length)}`,
  });
  console.info(
    `[e2e] E5: ${String(people.length)} people; in view ${String(first.length)} then ${String(second.length)} of ${String(otherIds.length)}`,
  );

  // The longest request line of a join through the proxy in this meeting (limit 8 kB).
  const longest = Math.max(...lines.map((line) => line.longestLine()));
  expect(longest).toBeGreaterThan(0);
  expect(longest).toBeLessThan(8192);
  test.info().annotations.push({
    type: 'media request line',
    description: `${String(longest)} bytes, the longest of a meeting of ${String(people.length)} (limit 8192)`,
  });
  console.info(`[e2e] E5: longest media request line ${String(longest)} bytes`);
});
