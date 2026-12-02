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
 * The bodies of the rows on screen (inside the scroller's box), top to bottom: what the reader
 * sees, without the rows the virtual list renders beyond the screen.
 */
function visibleBodies(page: Page, t: Texts): Promise<string[]> {
  return timeline(page, t)
    .getByRole('article')
    .evaluateAll((rows) => {
      const scroller = rows[0]?.closest('[data-virtuoso-scroller]');
      if (scroller === null || scroller === undefined) return [];
      const view = scroller.getBoundingClientRect();
      return rows
        .filter((row) => {
          const box = row.getBoundingClientRect();
          return box.bottom > view.top + 1 && box.top < view.bottom - 1;
        })
        .map((row) => {
          const description = document.getElementById(row.getAttribute('aria-describedby') ?? '');
          return (description?.firstElementChild?.textContent ?? '').trim();
        });
    });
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
  await expect.poll(() => distanceFromEnd(ada.page, t)).toBeLessThanOrEqual(1);
  const rows = await visibleBodies(ada.page, t);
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
  await expect.poll(() => distanceFromEnd(ada.page, t)).toBeLessThanOrEqual(1);
  await expect.poll(() => visibleBodies(ada.page, t)).toEqual(rows);

  // The kept window follows the conversation again: a new message appears in place.
  await send(ada.page, t, 'Birinci 41');
  await expect(messageRows(ada.page, t, 'Birinci 41')).toHaveCount(1);
  await expect.poll(() => distanceFromEnd(ada.page, t)).toBeLessThanOrEqual(1);
});
