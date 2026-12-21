// Flow D12 (flows.md, m5-audit-tests): calls and meetings by keyboard alone, in English (exit line
// 11). Ada uses no pointer from the moment her page is open: Can (with the mouse) calls her; she
// reaches Answer with the ring's own key (Ctrl+Shift+Space) and answers with Enter; in the call she
// reaches the microphone, the camera and Leave with Tab and works each with a key (muted, the
// camera on and off, the call ended on both sides). A second call she leaves ringing: the missed
// call's card. Then she hosts a meeting: she joins past the check, opens the people list, reaches
// Can's menu and removes him, all by key. Every place a key lands is asserted as the focused element.
// Both people's screens are English throughout: no Turkish text of the app's catalogues and no
// Turkish letter on the ring, the call window, the call's and the missed call's cards, the meeting's
// check, its views with the people list, the host's menu and the removed person's note (M3 and M4
// checked their screens the same way: english-dark.flow.ts, files-keyboard.flow.ts).
import { createTranslator } from '@yanki/i18n';
import type { Locator, Page } from '@playwright/test';
import { linkMessages } from '../../src/features/calls/meeting/link/messages.ts';
import { meetingMessages } from '../../src/features/calls/meeting/messages.ts';
import { unavailableMessages } from '../../src/features/calls/meeting/unavailable/messages.ts';
import { callsMessages } from '../../src/features/calls/messages.ts';
import { roomMessages } from '../../src/features/calls/room/messages.ts';
import { textMessages } from '../../src/text/messages.ts';
import { callMessages } from '../../src/ui/call/messages.ts';
import { mediaSkipReason } from '../rig/media.ts';
import { openConversation, send, startDirectChat, textsOf, turkishOnScreen } from './chat.ts';
import type { Person } from './fixtures.ts';
import { moveFocusTo } from './files.ts';
import {
  callNote,
  callWindow,
  cardLine,
  decodes,
  PEOPLE_CALLS_REAL,
  ringBox,
  serverCall,
  startCall,
} from './calls-real.ts';
import {
  createMeeting,
  expect,
  linkOf,
  liveKitParticipants,
  MEDIA_WAIT,
  meetingWindow,
  test,
} from './meetings.ts';
import { product, turkishOnlyPhrases } from './text.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

const TITLE = 'Keyboard meeting';

/** Letters of Turkish that English has not: a hard-coded Turkish text shows by them. */
const TURKISH_LETTERS = /[çğıİöşüÇĞÖŞÜ]/;

/**
 * What is Turkish on `page` now: phrases of the app's catalogues (the shared ones and the calls'
 * and meetings') and the lines of shown text or labels that hold a Turkish letter once the
 * product's own name (a name, the same in both languages) is taken out. Everything this flow
 * writes is English and the seeded names are ASCII, so both lists must stay empty.
 */
async function turkishLeft(page: Page, phrases: readonly string[]): Promise<string[]> {
  const fromCatalogues = await turkishOnScreen(page, phrases);
  const lines = await page.evaluate(() => {
    const labels = [...document.querySelectorAll('[aria-label],[placeholder],[title]')].flatMap(
      (element) =>
        ['aria-label', 'placeholder', 'title'].map((name) => element.getAttribute(name) ?? ''),
    );
    return [...document.body.innerText.split('\n'), ...labels];
  });
  return [
    ...fromCatalogues,
    ...lines.filter((line) => TURKISH_LETTERS.test(line.replaceAll(product.product, ''))),
  ];
}

/** The focused element is `target`, and the browser shows its focus (`:focus-visible`). */
async function landsOn(target: Locator): Promise<void> {
  await expect(target).toBeFocused();
  expect(
    await target.evaluate((element) => element.matches(':focus-visible')),
    'the focus is shown where it lands',
  ).toBe(true);
}

/** Moves the focus to `target` with Tab (or Shift+Tab) and asserts it landed there. */
async function tabTo(page: Page, target: Locator, key: 'Tab' | 'Shift+Tab' = 'Tab') {
  await moveFocusTo(page, target, key);
  await landsOn(target);
}

test('calls and meetings by keyboard alone, in English', async ({ person }) => {
  test.setTimeout(360_000);
  const [adaOrdinal, canOrdinal] = PEOPLE_CALLS_REAL.keyboard;
  const ada: Person = await person(adaOrdinal, { node: 'media', locale: 'en' });
  const can: Person = await person(canOrdinal, { node: 'media', locale: 'en' });
  const t = textsOf(ada);
  const tm = createTranslator(meetingMessages, 'en');
  const phrases = turkishOnlyPhrases([
    callsMessages,
    roomMessages,
    callMessages,
    meetingMessages,
    linkMessages,
    unavailableMessages,
    textMessages,
  ]);
  const english = async (where: string): Promise<void> => {
    for (const someone of [ada, can])
      expect(await turkishLeft(someone.page, phrases), `${where}, ${someone.displayName}`).toEqual(
        [],
      );
  };
  const { page } = ada;

  // Can starts the conversation (with the mouse); Ada only opens its address.
  const conversationId = await startDirectChat(can.page, t, ada.displayName);
  await send(can.page, t, 'Ready for a quick call?');
  await openConversation(page, t, conversationId);

  // 1. Can calls. Ada reaches Answer with the ring's key and answers with Enter.
  const answered = await startCall(can.page, t, conversationId);
  const ring = ringBox(page, can.displayName);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await english('the ring');
  const answer = ring.getByRole('button', { name: t.callKit('answer'), exact: true });
  await page.keyboard.press('Control+Shift+Space');
  await landsOn(answer);
  await page.keyboard.press('Enter');
  const adaWindow = callWindow(page, t, can.displayName);
  const canWindow = callWindow(can.page, t, ada.displayName);
  await expect(adaWindow).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(canWindow).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(ring).toBeHidden();
  expect((await serverCall(ada, answered)).call.state).toBe('CALL_STATE_ACTIVE');

  // The microphone (a rung call joins with it on): Space mutes it; Can's tile of her says so.
  const microphone = adaWindow.getByRole('button', { name: t.callKit('microphone'), exact: true });
  await expect(microphone).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
  await tabTo(page, microphone);
  await page.keyboard.press('Space');
  await expect(microphone).toHaveAttribute('aria-pressed', 'false', { timeout: MEDIA_WAIT });
  await landsOn(microphone);
  await expect(canWindow.getByRole('group', { name: ada.displayName })).toContainText(
    t.callKit('mutedMark'),
    { timeout: MEDIA_WAIT },
  );

  // The camera (off on a rung call): Enter turns it on, Can decodes her video; Enter turns it off.
  const camera = adaWindow.getByRole('button', { name: t.callKit('camera'), exact: true });
  await expect(camera).toHaveAttribute('aria-pressed', 'false', { timeout: MEDIA_WAIT });
  await tabTo(page, camera);
  await page.keyboard.press('Enter');
  await expect(camera).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
  await decodes(can, ada);
  await landsOn(camera);
  await page.keyboard.press('Enter');
  await expect(camera).toHaveAttribute('aria-pressed', 'false', { timeout: MEDIA_WAIT });
  await english('the call window');

  // Leave, by Tab and Enter: the call ends on both sides.
  const leave = adaWindow.getByRole('button', { name: t.callKit('leave'), exact: true });
  await tabTo(page, leave);
  await page.keyboard.press('Enter');
  await expect(adaWindow).toBeHidden({ timeout: MEDIA_WAIT });
  await expect(callNote(can.page, t, t.calls('outEnded'))).toBeVisible({ timeout: MEDIA_WAIT });
  await expect
    .poll(async () => (await serverCall(ada, answered)).call.outcome, { timeout: MEDIA_WAIT })
    .toBe('CALL_OUTCOME_COMPLETED');
  for (const someone of [ada, can])
    await expect(cardLine(someone.page, answered)).toBeVisible({ timeout: MEDIA_WAIT });
  await can.page.getByRole('button', { name: t.calls('dismiss'), exact: true }).click();
  await english("the call's card");

  // 2. Can calls again and Ada lets it ring out: the missed call's card, in English on both sides.
  const missed = await startCall(can.page, t, conversationId);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  const ringing = await serverCall(can, missed);
  const deadline =
    Date.parse((ringing.call as { ringDeadline?: string }).ringDeadline ?? '') -
    Date.parse(ringing.serverTime) +
    Date.now();
  expect(Number.isNaN(deadline)).toBe(false);
  await expect(ring).toBeHidden({ timeout: deadline - Date.now() + 5_000 });
  await expect(callNote(can.page, t, t.calls('outEnded'))).toBeVisible({ timeout: MEDIA_WAIT });
  await can.page.getByRole('button', { name: t.calls('dismiss'), exact: true }).click();
  expect((await serverCall(ada, missed)).call.outcome).toBe('CALL_OUTCOME_MISSED');
  const missedLine = t.text('callLine', { what: t.text('callCall'), how: t.text('callMissed') });
  for (const someone of [ada, can])
    await expect(cardLine(someone.page, missed)).toHaveText(missedLine, { timeout: MEDIA_WAIT });
  await english("the missed call's card");

  // 3. A meeting Ada hosts: she opens its link and joins past the check by key; Can joins too.
  const call = await createMeeting(ada.api, { title: TITLE });
  const link = linkOf(new URL(page.url()).origin, call);
  await page.goto(link);
  const check = page.locator('[data-call-window="check"]');
  await expect(check).toBeVisible({ timeout: MEDIA_WAIT });
  expect(await turkishLeft(page, phrases), "the meeting's check").toEqual([]);
  await tabTo(page, check.getByRole('button', { name: t.callRoom('checkJoin'), exact: true }));
  await page.keyboard.press('Enter');
  const adaMeeting = meetingWindow(page, t, TITLE);
  await expect(adaMeeting.locator('[data-meeting]')).toBeVisible({ timeout: MEDIA_WAIT });
  await can.page.goto(link);
  const canCheck = can.page.locator('[data-call-window="check"]');
  await expect(canCheck).toBeVisible({ timeout: MEDIA_WAIT });
  await canCheck.getByRole('button', { name: t.callRoom('checkJoin'), exact: true }).click();
  await expect(meetingWindow(can.page, t, TITLE).locator('[data-meeting]')).toBeVisible({
    timeout: MEDIA_WAIT,
  });
  await expect
    .poll(async () => (await liveKitParticipants(call.id)).map((p) => p.identity).sort(), {
      timeout: MEDIA_WAIT,
    })
    .toEqual([ada.userId, can.userId].sort());

  // The people list, by Tab and Enter.
  const peopleButton = adaMeeting.getByRole('button', {
    name: tm('peopleCount', { count: 2 }),
    exact: true,
  });
  await expect(peopleButton).toBeVisible({ timeout: MEDIA_WAIT });
  await tabTo(page, peopleButton);
  await page.keyboard.press('Enter');
  const panel = adaMeeting.locator('[data-meeting-people]');
  await expect(panel).toBeVisible();
  await english("the meeting's views with the people list");

  // Can's menu in the list (before the controls in the page's order: Shift+Tab), opened with
  // Enter; End reaches its last item, the removal; Enter asks once, Tab reaches the confirmation.
  const canActions = panel.getByRole('button', {
    name: tm('tileActions', { name: can.displayName }),
  });
  await tabTo(page, canActions, 'Shift+Tab');
  await page.keyboard.press('Enter');
  const menu = page.getByRole('menu');
  await expect(menu).toBeVisible();
  expect(await turkishLeft(page, phrases), "the host's menu").toEqual([]);
  const remove = menu.getByRole('menuitem', { name: tm('remove') });
  await page.keyboard.press('End');
  await expect(remove).toBeFocused();
  await page.keyboard.press('Enter');
  const confirm = page.locator('[data-meeting-remove-confirm]');
  await expect(confirm).toBeVisible();
  await tabTo(page, confirm);
  await page.keyboard.press('Enter');

  // Can is out: the host's notice, his own note, and the media server no longer has him.
  await expect(adaMeeting.locator('[data-meeting-notice]')).toHaveText(
    tm('removedDone', { name: can.displayName }),
    { timeout: MEDIA_WAIT },
  );
  await expect(callNote(can.page, t, t.calls('outRemoved'))).toBeVisible({ timeout: MEDIA_WAIT });
  await expect
    .poll(async () => (await liveKitParticipants(call.id)).map((p) => p.identity), {
      timeout: MEDIA_WAIT,
    })
    .not.toContain(can.userId);
  await english('after the removal');
});
