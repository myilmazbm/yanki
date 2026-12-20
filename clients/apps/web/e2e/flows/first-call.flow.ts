// Flow C1 (flows.md, m5-e2e-rig): the first real call between two browsers through the product.
// The node with real media (rig/media.ts: LiveKit 1.14.0 behind the node's signalling proxy, the
// browser's fake camera and microphone): one calls, the other's ring appears and is answered, both
// turn their camera on and each page decodes the other's video (frames counted by the remote
// tile's own <video>, not an element being there), the length counts, one hangs up, both see the
// end, the call's card is in both timelines, the server holds the call as completed and LiveKit no
// longer has its room. Generous waits: the flow checks that it works, not how fast (T18).
import type { Page } from '@playwright/test';
import { liveKitRooms, mediaSkipReason, nonLoopbackSockets } from '../rig/media.ts';
import { expect, test } from './fixtures.ts';
import type { Person } from './fixtures.ts';
import { openConversation, send, startDirectChat, textsOf, timeline } from './chat.ts';
import { callNote } from './calls-real.ts';
import { PEOPLE_MEDIA } from './people.ts';
import type { Texts } from './text.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

/** A real join's first steps take seconds on a shared machine: wait long, fail only when it never comes. */
const MEDIA_WAIT = 45_000;

interface CallJson {
  readonly call: {
    readonly id: string;
    readonly state: string;
    readonly outcome?: string;
    readonly answeredAt?: string;
    readonly endedAt?: string;
  };
}

/**
 * Frames the page has decoded and shown so far for `identity`'s video (the remote tile's own
 * element, `data-call-video`), and its size: what `getVideoPlaybackQuality` counts.
 */
function videoFrames(
  page: Page,
  identity: string,
): Promise<{ frames: number; width: number; height: number } | null> {
  return page.evaluate((key) => {
    const video = document.querySelector<HTMLVideoElement>(`video[data-call-video="${key}"]`);
    if (video === null) return null;
    return {
      frames: video.getVideoPlaybackQuality().totalVideoFrames,
      width: video.videoWidth,
      height: video.videoHeight,
    };
  }, identity);
}

/** Waits until `viewer`'s page decodes `sender`'s video: frames keep coming, with a real size. */
async function decodes(viewer: Person, sender: Person): Promise<void> {
  let first = 0;
  await expect
    .poll(
      async () => {
        const seen = await videoFrames(viewer.page, sender.userId);
        if (seen === null || seen.width === 0) return 0;
        first = seen.frames;
        return seen.frames;
      },
      {
        timeout: MEDIA_WAIT,
        message: `${viewer.displayName} decodes ${sender.displayName}'s video`,
      },
    )
    .toBeGreaterThan(0);
  // Still flowing a moment later: a frozen first frame would not count up.
  await expect
    .poll(async () => (await videoFrames(viewer.page, sender.userId))?.frames ?? 0, {
      timeout: MEDIA_WAIT,
    })
    .toBeGreaterThan(first + 10);
}

function callWindow(page: Page, t: Texts, name: string) {
  return page.getByRole('region', { name: t.callRoom('windowLabel', { name }) });
}

test('the first real call: ring, answer, video both ways, length, hang up, card and server', async ({
  person,
  rig,
  media,
}) => {
  test.setTimeout(240_000);
  const [ada, can] = await Promise.all(
    PEOPLE_MEDIA.firstCall.map((ordinal) => person(ordinal, { node: 'media' })),
  );
  if (ada === undefined || can === undefined) throw new Error('two people');
  const t = textsOf(ada);
  const { liveKitPid } = await media.node();

  // The request lines a real join sends through the node's proxy (the library carries its offer
  // in the address; the node's limit is Kestrel's 8 kB): measured, never printed with the query.
  const requestLines: number[] = [];
  for (const someone of [ada, can])
    someone.page.on('websocket', (socket) => {
      const url = new URL(socket.url());
      if (url.pathname.startsWith('/media/'))
        requestLines.push(`GET ${url.pathname}${url.search} HTTP/1.1`.length);
    });

  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'Seni bir dakikalığına arıyorum.');
  await openConversation(can.page, t, conversationId);

  // Ada calls.
  const started = ada.page.waitForResponse(
    (response) =>
      response.request().method() === 'POST' &&
      new URL(response.url()).pathname === `/api/v1/conversations/${conversationId}/calls`,
  );
  await ada.page.getByRole('button', { name: t.calls('startCall'), exact: true }).click();
  const startResponse = await started;
  expect(startResponse.status()).toBeLessThan(300);
  const callId = ((await startResponse.json()) as CallJson).call.id;

  // Can's ring appears and is answered.
  const ring = can.page.getByRole('dialog', { name: ada.displayName });
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await ring.getByRole('button', { name: t.callKit('answer'), exact: true }).click();

  // Both are in the call's window; a ringing call joins with the camera off: both turn it on.
  const adaWindow = callWindow(ada.page, t, can.displayName);
  const canWindow = callWindow(can.page, t, ada.displayName);
  for (const window of [adaWindow, canWindow]) {
    await expect(window).toBeVisible({ timeout: MEDIA_WAIT });
    const camera = window.getByRole('button', { name: t.callKit('camera'), exact: true });
    await expect(camera).toHaveAttribute('aria-pressed', 'false', { timeout: MEDIA_WAIT });
    await camera.click();
    await expect(camera).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
  }

  // Each side decodes the other's video.
  await decodes(ada, can);
  await decodes(can, ada);

  // The length counts (m:ss, ticking).
  const length = adaWindow.locator('header').getByText(/^\d+:\d{2}$/);
  await expect(length).toBeVisible({ timeout: MEDIA_WAIT });
  const before = (await length.textContent()) ?? '';
  await expect(length).not.toHaveText(before, { timeout: 10_000 });

  // While media flows LiveKit has the call's room and holds nothing beyond loopback (K3).
  expect(await liveKitRooms(rig.runDir)).toContain(callId);
  expect(await nonLoopbackSockets(liveKitPid)).toEqual([]);
  expect(requestLines.length).toBeGreaterThan(0);
  const longest = Math.max(...requestLines);
  test.info().annotations.push({
    type: 'media request line',
    description: `${String(longest)} bytes, the longest of ${String(requestLines.length)} (limit 8192)`,
  });
  console.info(`[e2e] C1: longest media request line ${String(longest)} bytes`);

  // Ada hangs up; both see the end.
  await adaWindow.getByRole('button', { name: t.callKit('leave'), exact: true }).click();
  await expect(adaWindow).toBeHidden({ timeout: MEDIA_WAIT });
  await expect(callNote(can.page, t, t.calls('outEnded'))).toBeVisible({ timeout: MEDIA_WAIT });

  // The card is in both timelines.
  for (const someone of [ada, can])
    await expect(timeline(someone.page, t).locator(`[data-call-card="${callId}"]`)).toBeVisible({
      timeout: MEDIA_WAIT,
    });

  // The server holds the call as completed, and LiveKit no longer has its room.
  const held = await ada.api.get<CallJson>(`/api/v1/calls/${callId}`);
  expect(held.call.state).toBe('CALL_STATE_ENDED');
  expect(held.call.outcome).toBe('CALL_OUTCOME_COMPLETED');
  expect(held.call.answeredAt).toBeDefined();
  await expect.poll(() => liveKitRooms(rig.runDir), { timeout: 60_000 }).not.toContain(callId);
});
