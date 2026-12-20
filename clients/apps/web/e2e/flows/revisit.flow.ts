// Flow B13 (flows.md): going back to a conversation opened a moment ago. The timeline window of
// the conversation is kept in memory (`@yanki/hooks`, keptTimelines.ts) and the revisit is drawn
// from it: the reader finds the same rows, at the newest message, as a first open would show.
import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import type { Person } from './fixtures.ts';
import { messageRows, openConversation, openFromList, send, textsOf, timeline } from './chat.ts';
import { PEOPLE_S } from './people.ts';
import type { Texts } from './text.ts';

/** A team of `owner` alone with two channels, made through the API; the channels' ids. */
async function twoChannels(owner: Person, titles: readonly [string, string]): Promise<string[]> {
  const created = await owner.api.post<{ team: { id: string } }>('/api/v1/teams', {
    requestId: randomUUID(),
    name: 'Geri dönüş',
  });
  const ids: string[] = [];
  for (const title of titles) {
    const made = await owner.api.post<{ conversation: { id: string } }>(
      `/api/v1/teams/${created.team.id}/channels`,
      { requestId: randomUUID(), title, visibility: 'private' },
    );
    ids.push(made.conversation.id);
  }
  return ids;
}

/** How far the timeline's scroller is from its end, in px (0: at the newest message). */
function distanceFromEnd(page: Page, t: Texts): Promise<number> {
  return timeline(page, t).evaluate((feed) => {
    const scroller = feed.closest('[data-virtuoso-scroller]');
    if (scroller === null) throw new Error('no scroller');
    return Math.round(scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight);
  });
}

/**
 * The bodies of the rows the reader sees, top to bottom, once the list is at rest at the newest
 * message: every drawn row whose middle lies inside the scroller's box (a row cut by the edge
 * counts when most of it shows; a row whose edge only touches the box never counts, so a pixel
 * of difference in the end position does not change the answer). Read from the rows the list
 * drew (`data-row`), not from the accessibility tree, which leaves out a row for as long as it is
 * hidden. `null` while the list is not at its end.
 */
function rowsSeen(page: Page, t: Texts): Promise<string[] | null> {
  return timeline(page, t).evaluate((feed) => {
    const scroller = feed.closest('[data-virtuoso-scroller]');
    if (scroller === null) return null;
    if (scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight > 1) return null;
    const view = scroller.getBoundingClientRect();
    return [...feed.querySelectorAll<HTMLElement>('[data-row]')]
      .filter((row) => {
        const box = row.getBoundingClientRect();
        const middle = (box.top + box.bottom) / 2;
        return middle > view.top && middle < view.bottom;
      })
      .map((row) => {
        const article = row.matches('[aria-describedby]')
          ? row
          : row.querySelector('[aria-describedby]');
        const description = document.getElementById(
          article?.getAttribute('aria-describedby') ?? '',
        );
        return (description?.firstElementChild?.textContent ?? '').trim();
      });
  });
}

/**
 * {@link rowsSeen} once the list has settled: the same answer in two readings in a row (the
 * virtual list draws, measures and draws again in its first frames). When it never settles, the
 * failure names every reading (the distance from the end and the rows): the flow failed once in
 * about seventy constrained runs and the state it saw was not kept.
 */
async function settledRows(page: Page, t: Texts): Promise<string[]> {
  const read: { last: string[] | null; settled: string[] | null } = { last: null, settled: null };
  const readings: string[] = [];
  try {
    await expect
      .poll(async () => {
        const now = await rowsSeen(page, t);
        const distance = await distanceFromEnd(page, t).catch(() => Number.NaN);
        readings.push(`${String(distance)} px: ${JSON.stringify(now)}`);
        if (now !== null && JSON.stringify(read.last) === JSON.stringify(now)) read.settled = now;
        read.last = now;
        return read.settled !== null;
      })
      .toBe(true);
  } catch (error) {
    throw new Error(`the list never settled at its end; readings:\n${readings.join('\n')}`, {
      cause: error,
    });
  }
  return read.settled ?? [];
}

test('revisit: a conversation opened a moment ago shows the same rows at the newest message', async ({
  person,
}) => {
  const ada = await person(PEOPLE_S.revisit);
  const t = textsOf(ada);
  const [first] = await twoChannels(ada, ['Birinci kanal', 'İkinci kanal']);
  if (first === undefined) throw new Error('no channel');

  // More messages than the screen holds; then the page is loaded again, so the conversation opens
  // as today's path opens it (placed from the local store): the rows on screen there are the
  // reference.
  await openConversation(ada.page, t, first);
  for (let index = 1; index <= 40; index += 1) await send(ada.page, t, `Birinci ${String(index)}`);
  await expect(messageRows(ada.page, t, 'Birinci 40')).toHaveCount(1);
  await openConversation(ada.page, t, first);
  await expect(messageRows(ada.page, t, 'Birinci 40')).toHaveCount(1);
  const rows = await settledRows(ada.page, t);
  expect(rows.at(-1)).toBe('Birinci 40');

  // The reader scrolls up, goes to the other conversation, writes there, and comes back.
  await expect
    .poll(async () => {
      await timeline(ada.page, t).hover();
      await ada.page.mouse.wheel(0, -2000);
      return distanceFromEnd(ada.page, t);
    })
    .toBeGreaterThan(100);
  await openFromList(ada.page, t, 'İkinci kanal');
  await send(ada.page, t, 'İkinci kanalda bir mesaj');
  await expect(messageRows(ada.page, t, 'İkinci kanalda bir mesaj')).toHaveCount(1);
  await openFromList(ada.page, t, 'Birinci kanal');

  // As the first open: the newest message at the bottom, the same rows on screen.
  await expect(messageRows(ada.page, t, 'Birinci 40')).toHaveCount(1);
  expect(await settledRows(ada.page, t)).toEqual(rows);

  // The kept window follows the conversation again: a new message appears in place.
  await send(ada.page, t, 'Birinci 41');
  await expect(messageRows(ada.page, t, 'Birinci 41')).toHaveCount(1);
  await expect.poll(() => distanceFromEnd(ada.page, t)).toBeLessThanOrEqual(1);
});
