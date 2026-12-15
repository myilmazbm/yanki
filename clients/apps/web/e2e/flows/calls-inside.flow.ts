// Flow D4 (flows.md, m5-e2e-calls): inside a call. What one side turns off and on is seen and heard
// on the other (the page's own WebRTC statistics, not elements: sound energy received, frames
// decoded); the device menu lists the fake devices and a microphone chosen there is heard; the
// length is the server's (Can's device clock is seven minutes behind, his window counts the same
// length as Ada's and as the server's answer time says); Can reloads the page and comes back into
// the call, and Ada's picture returns on his side. The audio's codec is read from the statistics
// (T17: RED, docs/m5-measurements.md).
import { expect, test } from './fixtures.ts';
import type { Person } from './fixtures.ts';
import { openConversation, send, startDirectChat, textsOf } from './chat.ts';
import { mediaSkipReason } from '../rig/media.ts';
import {
  callNote,
  callWindow,
  cameraOn,
  decodes,
  keepsRising,
  MEDIA_WAIT,
  mediaReading,
  PEOPLE_CALLS_REAL,
  ringBox,
  serverCall,
  shownLength,
  standsStill,
  startCall,
  watchPeers,
} from './calls-real.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

/** Can's device clock runs this far behind (Date only; the page's monotonic clock is untouched). */
const SKEW_MS = -7 * 60 * 1000;

/** The fake microphone's beep, received: energy rises by more than this within 1.5 s. */
const HEARD = 0.001;
/** Received while the other side's microphone is off: at most this much energy in 2 s. */
const SILENT = 0.0001;

/**
 * A closed tab ends a 1:1 call within this: the media server's own finding that the person is gone
 * (about 20 s measured), P48's 45 s for a seat whose media left, one 30 s reconciliation pass, and
 * room to spare. Today's server ends it at the first of these.
 */
const CLOSED_TAB_ENDS_MS = 150_000;

test('inside a call: toggles seen and heard, devices, the length, a reload, the codec', async ({
  person,
}) => {
  test.setTimeout(330_000);
  const [adaOrdinal, canOrdinal] = PEOPLE_CALLS_REAL.inCall;
  const ada = await person(adaOrdinal, { node: 'media' });
  const can = await person(canOrdinal, { node: 'media' });
  await can.context.addInitScript((skew: number) => {
    const Native = Date;
    class Skewed extends Native {
      constructor(...args: unknown[]) {
        if (args.length === 0) super(Native.now() + skew);
        else super(...(args as [string]));
      }

      static override now(): number {
        return Native.now() + skew;
      }
    }
    window.Date = Skewed as DateConstructor;
  }, SKEW_MS);
  await watchPeers(ada);
  await watchPeers(can);
  expect((await can.page.evaluate(() => Date.now())) - Date.now()).toBeLessThan(SKEW_MS + 60_000);
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'Sesim geliyor mu?');
  await openConversation(can.page, t, conversationId);

  const callId = await startCall(ada.page, t, conversationId);
  const ring = ringBox(can.page, ada.displayName);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await ring.getByRole('button', { name: t.callKit('answer'), exact: true }).click();
  const adaWindow = callWindow(ada.page, t, can.displayName);
  const canWindow = callWindow(can.page, t, ada.displayName);
  for (const window of [adaWindow, canWindow]) {
    await expect(window).toBeVisible({ timeout: MEDIA_WAIT });
    await cameraOn(window, t);
  }
  await decodes(ada, can);
  await decodes(can, ada);
  // Both hear each other (the fake microphone beeps).
  await keepsRising(can.page, 'audioEnergy', HEARD, 'Can hears Ada');
  await keepsRising(ada.page, 'audioEnergy', HEARD, 'Ada hears Can');

  // Ada's microphone off: Can hears nothing and sees her muted; on again: he hears her.
  const microphone = adaWindow.getByRole('button', { name: t.callKit('microphone'), exact: true });
  await microphone.click();
  await expect(microphone).toHaveAttribute('aria-pressed', 'false');
  await standsStill(can.page, 'audioEnergy', SILENT, 'Can hears nothing of Ada');
  const adaTile = canWindow.locator(`[data-call-tile="${ada.userId}"]`);
  await expect(adaTile).toContainText(t.callKit('mutedMark'), { timeout: MEDIA_WAIT });
  await microphone.click();
  await expect(microphone).toHaveAttribute('aria-pressed', 'true');
  await keepsRising(can.page, 'audioEnergy', HEARD, 'Can hears Ada again');
  await expect(adaTile).not.toContainText(t.callKit('mutedMark'), { timeout: MEDIA_WAIT });

  // Ada's camera off: Can decodes no frame of her; on again: her picture comes back.
  const camera = adaWindow.getByRole('button', { name: t.callKit('camera'), exact: true });
  await camera.click();
  await expect(camera).toHaveAttribute('aria-pressed', 'false');
  await standsStill(can.page, 'videoFrames', 0, 'Can decodes no frame of Ada');
  await camera.click();
  await expect(camera).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
  await keepsRising(can.page, 'videoFrames', 10, 'Can decodes Ada again');
  await decodes(can, ada);

  // The device menu lists the fake devices; another microphone, chosen there, is heard.
  await adaWindow.getByRole('button', { name: t.callKit('more'), exact: true }).click();
  const menu = ada.page.getByRole('menu');
  const microphones = menu.getByRole('group', { name: t.callKit('deviceMicrophone') });
  const choices = microphones.getByRole('menuitemradio');
  await expect(choices.first()).toBeVisible();
  const names = await choices.allTextContents();
  console.info(`[e2e] D4: microphones ${JSON.stringify(names)}`);
  expect(names.length, 'the fake microphones are listed').toBeGreaterThan(1);
  await expect(menu.getByRole('group', { name: t.callKit('deviceCamera') })).toBeVisible();
  const other = choices.filter({ hasNotText: names.find((_, i) => i === 0) ?? '' }).first();
  const chosen = (await other.textContent()) ?? '';
  await other.click();
  await adaWindow.getByRole('button', { name: t.callKit('more'), exact: true }).click();
  await expect(
    ada.page.getByRole('menu').getByRole('menuitemradio', { name: chosen, checked: true }),
  ).toBeVisible();
  await ada.page.keyboard.press('Escape');
  await keepsRising(can.page, 'audioEnergy', HEARD, "Can hears Ada's other microphone");

  // The length is the server's: both windows, Can's clock seven minutes behind, and the server's
  // answer time agree within a second.
  const lengths = async (): Promise<number> => {
    const [mine, his, held] = await Promise.all([
      shownLength(adaWindow),
      shownLength(canWindow),
      serverCall(ada, callId),
    ]);
    if (mine === null || his === null || held.call.answeredAt === undefined)
      return Number.POSITIVE_INFINITY;
    const server = (Date.parse(held.serverTime) - Date.parse(held.call.answeredAt)) / 1000;
    return Math.max(Math.abs(mine - his), Math.abs(mine - server), Math.abs(his - server));
  };
  await expect.poll(lengths, { timeout: MEDIA_WAIT }).toBeLessThanOrEqual(1.5);

  // The codec of the audio (T17): what the browser offered and the media server answered, and
  // what each side sends and receives now.
  for (const [who, someone] of [
    ['Ada', ada],
    ['Can', can],
  ] as [string, Person][]) {
    const reading = await mediaReading(someone.page);
    const line = `${who}: microphone ${JSON.stringify(reading.microphone)}, sends ${JSON.stringify(reading.audioOutCodecs)}, receives ${JSON.stringify(reading.audioInCodecs)}`;
    console.info(`[e2e] D4 audio codecs: ${line}`);
    test.info().annotations.push({ type: 'audio codecs', description: line });
  }
  // Whether RED is sent (the payload type above cannot say): Ada's audio payload per packet over
  // five seconds, set against a run with RED off (docs/m5-measurements.md).
  const first = (await mediaReading(ada.page)).microphone;
  await ada.page.waitForTimeout(5_000);
  const last = (await mediaReading(ada.page)).microphone;
  if (first !== null && last !== null && last.packetsSent > first.packetsSent) {
    const packets = last.packetsSent - first.packetsSent;
    const perPacket = (last.bytesSent - first.bytesSent) / packets;
    const line = `Ada: ${perPacket.toFixed(1)} payload bytes per packet over ${String(packets)} packets in 5 s`;
    console.info(`[e2e] D4 audio payload: ${line}`);
    test.info().annotations.push({ type: 'audio payload', description: line });
  }

  // Can reloads: he comes back into the call; Ada's picture returns on his side, his on hers; the
  // length goes on from where it was.
  const before = (await shownLength(canWindow)) ?? 0;
  await can.page.reload();
  await expect(canWindow).toBeVisible({ timeout: MEDIA_WAIT });
  await decodes(can, ada);
  await expect.poll(() => shownLength(canWindow), { timeout: MEDIA_WAIT }).toBeGreaterThan(before);
  await expect.poll(lengths, { timeout: MEDIA_WAIT }).toBeLessThanOrEqual(1.5);
  await keepsRising(can.page, 'audioEnergy', HEARD, 'Can hears Ada after the reload');
  expect((await serverCall(ada, callId)).call.state).toBe('CALL_STATE_ACTIVE');

  // Can closes the tab (no "leave" is sent from a page on its way out): the media server finds him
  // gone and the call ends for Ada. The limit is the decided rule's (P48), not today's time; the
  // annotation keeps the time measured.
  const closed = Date.now();
  await can.page.close();
  await expect(callNote(ada.page, t, t.calls('outEnded'))).toBeVisible({
    timeout: CLOSED_TAB_ENDS_MS,
  });
  const ended = Date.now() - closed;
  console.info(`[e2e] D4: the call ended ${String(ended)} ms after the other tab closed`);
  test
    .info()
    .annotations.push({ type: 'closed tab', description: `ended after ${String(ended)} ms` });
  expect((await serverCall(ada, callId)).call.outcome).toBe('CALL_OUTCOME_COMPLETED');
});
