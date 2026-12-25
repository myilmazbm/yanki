// Flow D4 (flows.md, m5-e2e-calls): inside a call. What one side turns off and on is seen and heard
// on the other (the page's own WebRTC statistics, not elements: sound energy received, frames
// decoded); the device menu lists the fake devices and a microphone chosen there is heard, and one
// chosen while the microphone is off stays unheard until it is turned on; one that cannot be opened
// leaves the one in use heard, and one that was unplugged gives way to the default; the length is the
// server's (Can's device clock is seven minutes behind, his window counts the same length as Ada's
// and as the server's answer time says); Can reloads the page and comes back into the call, and
// Ada's picture returns on his side, his microphone as it was when the page went (once on, once
// muted: never more open; P52 a). The audio's codec is read from the statistics
// (T17: RED, docs/m5-measurements.md). Can closes his tab: Ada is told in words at once that his
// connection dropped, and the call ends after P48's 45 s (P52 b).
import type { Page } from '@playwright/test';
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
 * A closed tab ends a 1:1 call within this: the page tells the media server it goes (at once), P48's
 * 45 s for a seat whose media left, one 30 s reconciliation pass, and room to spare.
 */
const CLOSED_TAB_ENDS_MS = 150_000;

/** Ada is told that Can's connection dropped within this of his tab closing (the rule: a second or two). */
const DROPPED_NOTE_MS = 5_000;

/** The label of the microphone the page's connection sends (`watchPeers` first). */
function sentMicrophone(page: Page): Promise<string | undefined> {
  return page.evaluate(() => {
    const kept = window as unknown as { __yankiE2ePeers?: RTCPeerConnection[] };
    return (kept.__yankiE2ePeers ?? [])
      .flatMap((peer) => peer.getSenders())
      .map((sender) => sender.track)
      .find((track) => track?.kind === 'audio')?.label;
  });
}

/**
 * From now on the page's browser refuses the microphone labelled `label`: `busy` as one another
 * program holds, `gone` as one that was unplugged (it is not listed either); `undefined`: as it was.
 */
function refuseMicrophone(page: Page, label: string, how: 'busy' | 'gone' | undefined) {
  return page.evaluate(
    async ([name, refusal]) => {
      const media = navigator.mediaDevices;
      Reflect.deleteProperty(media, 'getUserMedia');
      Reflect.deleteProperty(media, 'enumerateDevices');
      if (refusal === undefined) return;
      const id = (await media.enumerateDevices()).find((d) => d.label === name)?.deviceId;
      const open = media.getUserMedia.bind(media);
      const list = media.enumerateDevices.bind(media);
      media.getUserMedia = async (constraints) => {
        if (JSON.stringify(constraints?.audio ?? null).includes(`{"exact":"${id ?? ''}"}`))
          throw refusal === 'busy'
            ? new DOMException('Could not start audio source', 'NotReadableError')
            : new OverconstrainedError('deviceId');
        return await open(constraints);
      };
      if (refusal === 'gone')
        media.enumerateDevices = async () => (await list()).filter((d) => d.deviceId !== id);
    },
    [label, how] as const,
  );
}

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

  // Chosen while hers is off: it stays off (Can hears nothing); turned on, the chosen one is sent.
  expect(await sentMicrophone(ada.page)).toBe(chosen);
  await microphone.click();
  await expect(microphone).toHaveAttribute('aria-pressed', 'false');
  await adaWindow.getByRole('button', { name: t.callKit('more'), exact: true }).click();
  const back = names.find((name) => name !== chosen) ?? '';
  await ada.page.getByRole('menu').getByRole('menuitemradio', { name: back }).click();
  await standsStill(can.page, 'audioEnergy', SILENT, 'Can hears nothing of a microphone chosen');
  await expect(microphone).toHaveAttribute('aria-pressed', 'false');
  expect(await sentMicrophone(ada.page), 'nothing is opened by the choice').toBe(chosen);
  await microphone.click();
  await expect(microphone).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
  await expect.poll(() => sentMicrophone(ada.page), { timeout: MEDIA_WAIT }).toBe(back);
  await keepsRising(can.page, 'audioEnergy', HEARD, 'Can hears the one she chose while off');

  // Another program holds the one she switches to: the one in use stays on and heard, and marked.
  const more = adaWindow.getByRole('button', { name: t.callKit('more'), exact: true });
  await refuseMicrophone(ada.page, chosen, 'busy');
  await more.click();
  await ada.page.getByRole('menu').getByRole('menuitemradio', { name: chosen }).click();
  const problem = adaWindow.locator('[data-call-problem]');
  await expect(problem).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(microphone).toHaveAttribute('aria-pressed', 'true');
  expect(await sentMicrophone(ada.page)).toBe(back);
  await keepsRising(can.page, 'audioEnergy', HEARD, 'Can hears Ada after a switch that failed');
  await more.click();
  await expect(
    ada.page.getByRole('menu').getByRole('menuitemradio', { name: back, checked: true }),
  ).toBeVisible();
  await ada.page.keyboard.press('Escape');
  // Free again: "Try again" opens it.
  await refuseMicrophone(ada.page, chosen, undefined);
  await problem.getByRole('button').click();
  await expect(problem).toHaveCount(0, { timeout: MEDIA_WAIT });
  await expect.poll(() => sentMicrophone(ada.page), { timeout: MEDIA_WAIT }).toBe(chosen);
  await keepsRising(can.page, 'audioEnergy', HEARD, 'Can hears the one she tried again');

  // Unplugged while hers is on: off and said; turned on, the default is heard and nothing is said.
  await refuseMicrophone(ada.page, chosen, 'gone');
  await ada.page.evaluate(() => {
    const kept = window as unknown as { __yankiE2ePeers?: RTCPeerConnection[] };
    for (const peer of kept.__yankiE2ePeers ?? [])
      for (const sender of peer.getSenders())
        if (sender.track?.kind === 'audio') {
          // As the browser: the track ends and says so (a stop alone raises no event).
          sender.track.stop();
          sender.track.dispatchEvent(new Event('ended'));
        }
  });
  await expect(microphone).toHaveAttribute('aria-pressed', 'false', { timeout: MEDIA_WAIT });
  await expect(problem).toBeVisible();
  await microphone.click();
  await expect(microphone).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
  await expect(problem).toHaveCount(0);
  expect(await sentMicrophone(ada.page)).not.toBe(chosen);
  await keepsRising(can.page, 'audioEnergy', HEARD, 'Can hears the default');
  await refuseMicrophone(ada.page, chosen, undefined);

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

  // Can reloads with his microphone on: he comes back into the call by himself, the microphone on
  // and heard, the camera off; Ada's picture returns on his side; the length goes on from where it
  // was (P52 a).
  const canMicrophone = canWindow.getByRole('button', {
    name: t.callKit('microphone'),
    exact: true,
  });
  await expect(canMicrophone).toHaveAttribute('aria-pressed', 'true');
  const before = (await shownLength(canWindow)) ?? 0;
  await can.page.reload();
  await expect(canWindow).toBeVisible({ timeout: MEDIA_WAIT });
  await decodes(can, ada);
  await expect(canMicrophone).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
  await expect(
    canWindow.getByRole('button', { name: t.callKit('camera'), exact: true }),
  ).toHaveAttribute('aria-pressed', 'false');
  await keepsRising(ada.page, 'audioEnergy', HEARD, 'Ada hears Can after his reload');
  await expect.poll(() => shownLength(canWindow), { timeout: MEDIA_WAIT }).toBeGreaterThan(before);
  await expect.poll(lengths, { timeout: MEDIA_WAIT }).toBeLessThanOrEqual(1.5);
  await keepsRising(can.page, 'audioEnergy', HEARD, 'Can hears Ada after the reload');
  expect((await serverCall(ada, callId)).call.state).toBe('CALL_STATE_ACTIVE');

  // Can mutes and reloads: he comes back muted (never more open than he left it), Ada hears
  // nothing of him and sees him muted; he turns it on and is heard again.
  await canMicrophone.click();
  await expect(canMicrophone).toHaveAttribute('aria-pressed', 'false');
  await can.page.reload();
  await expect(canWindow).toBeVisible({ timeout: MEDIA_WAIT });
  await decodes(can, ada);
  await expect(canMicrophone).toHaveAttribute('aria-pressed', 'false');
  await standsStill(
    ada.page,
    'audioEnergy',
    SILENT,
    'Ada hears nothing of Can, muted, after his reload',
  );
  await expect(adaWindow.locator(`[data-call-tile="${can.userId}"]`)).toContainText(
    t.callKit('mutedMark'),
    { timeout: MEDIA_WAIT },
  );
  await canMicrophone.click();
  await expect(canMicrophone).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
  await keepsRising(ada.page, 'audioEnergy', HEARD, 'Ada hears Can again after he unmuted');
  expect((await serverCall(ada, callId)).call.state).toBe('CALL_STATE_ACTIVE');

  // Can closes the tab: the page tells the media server it goes, so Ada is told at once, in words,
  // that his connection dropped and he is waited for; his seat waits P48's 45 s and the 1:1 call
  // then ends as completed. The annotations keep the times measured.
  const closed = Date.now();
  await can.page.close();
  const dropped = adaWindow.locator('[data-call-dropped]');
  await expect(dropped).toHaveText(t.callRoom('otherDropped', { name: can.displayName }), {
    timeout: DROPPED_NOTE_MS,
  });
  const told = Date.now() - closed;
  await expect(callNote(ada.page, t, t.calls('outEnded'))).toBeVisible({
    timeout: CLOSED_TAB_ENDS_MS,
  });
  const ended = Date.now() - closed;
  const line = `told after ${String(told)} ms, the call ended after ${String(ended)} ms`;
  console.info(`[e2e] D4: the other tab closed: ${line}`);
  test.info().annotations.push({ type: 'closed tab', description: line });
  expect(ended).toBeGreaterThanOrEqual(45_000);
  expect((await serverCall(ada, callId)).call.outcome).toBe('CALL_OUTCOME_COMPLETED');
});
