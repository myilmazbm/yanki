// Flow D9 (flows.md, m5-e2e-calls): the "live, join" band and the list in a real browser. The band
// above the timeline comes when a call starts in the conversation and goes when it ends; the rows
// on the screen do not move, not even for one frame: in the middle of a long list and at its end
// (where the list stays at its end). Every frame's position of one row is recorded while the band
// comes and goes (the layout code is tested in jsdom with a modelled clamp, m5-web-surfaces).
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import type { Person } from './fixtures.ts';
import {
  messageRows,
  openConversation,
  send,
  serverHistory,
  startDirectChat,
  textsOf,
} from './chat.ts';
import { mediaSkipReason } from '../rig/media.ts';
import type { Texts } from './text.ts';
import { band, cardLine, MEDIA_WAIT, PEOPLE_CALLS_REAL, ringBox, startCall } from './calls-real.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

const COUNT = 40;
const body = (n: number) => `Vardiya notu ${String(n).padStart(2, '0')}: kontrol tamam.`;

/** One frame: the watched row's top (null when it is not drawn) and the band's height. */
interface Frame {
  readonly top: number | null;
  readonly band: number;
}

/**
 * Starts recording, on every animation frame, the top of the row whose body contains `text` and
 * the band's height.
 */
async function watchRow(page: Page, text: string): Promise<void> {
  await page.evaluate((wanted) => {
    const state = window as unknown as { __frames: Frame[]; __watch: boolean };
    state.__frames = [];
    state.__watch = true;
    const tick = () => {
      let top: number | null = null;
      for (const row of document.querySelectorAll('[role="feed"] article')) {
        const description = document.getElementById(row.getAttribute('aria-describedby') ?? '');
        if (description?.textContent.includes(wanted) === true) {
          top = row.getBoundingClientRect().top;
          break;
        }
      }
      const band = document.querySelector<HTMLElement>('[data-call-band]')?.offsetHeight ?? 0;
      state.__frames.push({ top, band });
      if (state.__watch) requestAnimationFrame(tick);
    };
    requestAnimationFrame(tick);
  }, text);
}

/** Waits until five frames were drawn with the band as it is now, then stops recording. */
async function framesAfter(page: Page): Promise<Frame[]> {
  const read = () => page.evaluate(() => (window as unknown as { __frames: Frame[] }).__frames);
  await expect
    .poll(async () => {
      const frames = await read();
      const last = frames.at(-1);
      let settled = 0;
      for (let i = frames.length - 1; i >= 0 && last !== undefined; i -= 1) {
        if ((frames[i]?.band ?? 0) > 0 !== last.band > 0) break;
        settled += 1;
      }
      return settled;
    })
    .toBeGreaterThanOrEqual(5);
  return page.evaluate(() => {
    const state = window as unknown as { __frames: Frame[]; __watch: boolean };
    state.__watch = false;
    return state.__frames;
  });
}

/** The timeline's scroller: how far from its end it is (0 at the end). */
function fromEnd(page: Page): Promise<number> {
  return page.evaluate(() => {
    const scroller = document.querySelector<HTMLElement>(
      '[data-call-band] + * [data-virtuoso-scroller]',
    );
    if (scroller === null) return Number.NaN;
    return scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight;
  });
}

/**
 * Scrolls the timeline to its end (again while it grows) until it stays there: two readings a
 * second apart both at the end.
 */
async function toEnd(page: Page): Promise<void> {
  let since = Date.now();
  await expect
    .poll(
      async () => {
        if ((await fromEnd(page)) <= 1) return Date.now() - since;
        await page.evaluate(() => {
          const scroller = document.querySelector<HTMLElement>(
            '[data-call-band] + * [data-virtuoso-scroller]',
          );
          if (scroller !== null) scroller.scrollTop = scroller.scrollHeight;
        });
        since = Date.now();
        return 0;
      },
      { intervals: [250] },
    )
    .toBeGreaterThanOrEqual(1_000);
}

/**
 * The frames saw the band's change (frames before it and after it), the row was drawn in every
 * frame, and its top moved by at most a pixel.
 */
function steady(frames: readonly Frame[], what: string): void {
  const shown = frames.map((frame) => frame.band > 0);
  expect(new Set(shown).size, `${what}: frames before and after the band's change`).toBe(2);
  expect(
    frames.filter((frame) => frame.top === null),
    `${what}: the row stayed drawn`,
  ).toEqual([]);
  const tops = frames.map((frame) => frame.top ?? 0);
  expect(
    Math.max(...tops) - Math.min(...tops),
    `${what}: the row did not move`,
  ).toBeLessThanOrEqual(1);
}

/** Ada rings: Can's band comes (his ring with it). Returns the call's id. */
async function bandComes(
  ada: { page: Page },
  can: { page: Page },
  t: Texts,
  conversationId: string,
) {
  const callId = await startCall(ada.page, t, conversationId);
  await expect(band(can.page)).toContainText(t.calls('bandCall'), { timeout: MEDIA_WAIT });
  return callId;
}

/** Can declines: the band goes, and the call's card is written at the end of the conversation. */
async function bandGoes(
  ada: { page: Page },
  can: Person,
  t: Texts,
  conversationId: string,
  adaName: string,
  callId: string,
): Promise<void> {
  const ring = ringBox(can.page, adaName);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await ring.getByRole('button', { name: t.callKit('decline'), exact: true }).click();
  await expect(band(can.page)).not.toContainText(t.calls('bandCall'), { timeout: MEDIA_WAIT });
  // The card is written (below the rows on the screen in the middle of the list).
  await expect
    .poll(
      async () =>
        ((await serverHistory(can.api, conversationId)).at(-1) as { call?: { callId?: string } })
          .call?.callId,
      { timeout: MEDIA_WAIT },
    )
    .toBe(callId);
  // The caller's note of the ended call goes too, for the next ring.
  await ada.page.getByRole('button', { name: t.calls('dismiss'), exact: true }).click();
}

test('the band comes and goes and the rows on the screen stay where they are', async ({
  person,
}) => {
  test.setTimeout(240_000);
  const [ada, can] = await Promise.all(
    PEOPLE_CALLS_REAL.band.map((ordinal) => person(ordinal, { node: 'media' })),
  );
  if (ada === undefined || can === undefined) throw new Error('two people');
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, body(1));
  // Can has the conversation open while the rest arrives: his list holds them all and follows.
  await openConversation(can.page, t, conversationId);
  for (let n = 2; n <= COUNT; n += 1) await send(ada.page, t, body(n));
  await expect(messageRows(can.page, t, body(COUNT))).toBeVisible();

  // To the newest message, then a little up: the middle of the list.
  await toEnd(can.page);
  await expect(messageRows(can.page, t, body(COUNT))).toBeInViewport();
  await can.page.evaluate(() => {
    const scroller = document.querySelector<HTMLElement>(
      '[data-call-band] + * [data-virtuoso-scroller]',
    );
    if (scroller !== null) scroller.scrollTop -= 500;
  });
  await expect.poll(() => fromEnd(can.page)).toBeGreaterThan(200);
  // In the middle of the list: a row there stays where it is while the band comes and goes.
  const middle = await can.page.evaluate(() => {
    const scroller = document.querySelector<HTMLElement>(
      '[data-call-band] + * [data-virtuoso-scroller]',
    );
    const top = (scroller?.getBoundingClientRect().top ?? 0) + 150;
    for (const row of document.querySelectorAll('[role="feed"] article')) {
      const description = document.getElementById(row.getAttribute('aria-describedby') ?? '');
      const found = /Vardiya notu \d+: kontrol tamam\./.exec(description?.textContent ?? '');
      if (row.getBoundingClientRect().top > top && found !== null) return found[0];
    }
    return '';
  });
  expect(middle).toMatch(/^Vardiya notu/);
  await watchRow(can.page, middle);
  const first = await bandComes(ada, can, t, conversationId);
  steady(await framesAfter(can.page), 'in the middle, the band comes');
  await watchRow(can.page, middle);
  await bandGoes(ada, can, t, conversationId, ada.displayName, first);
  steady(await framesAfter(can.page), 'in the middle, the band goes (and a card is added below)');
  expect(await fromEnd(can.page)).toBeGreaterThan(200);

  // At the end of the list: the newest row stays where it is, and the list stays at its end.
  await toEnd(can.page);
  await expect(messageRows(can.page, t, body(COUNT))).toBeInViewport();
  // The newest row is the first call's card, the last message is just above it.
  await watchRow(can.page, body(COUNT));
  const second = await bandComes(ada, can, t, conversationId);
  steady(await framesAfter(can.page), 'at the end, the band comes');
  expect(await fromEnd(can.page), 'the list stays at its end').toBeLessThanOrEqual(1);
  // The band goes as the second card arrives: the list follows the card and stays at its end.
  await bandGoes(ada, can, t, conversationId, ada.displayName, second);
  await expect(cardLine(can.page, second)).toBeInViewport();
  await expect.poll(() => fromEnd(can.page)).toBeLessThanOrEqual(1);
});
