// How long the media library keeps trying to get a call's signal connection back
// (m5-call-node-away). The signal runs through the Yanki node; sound and picture do not. While the
// node is away and the media server runs, they go on for as long as the library tries: when it
// gives up they stop for everyone in the call.
//
// The library asks after every failed try. It passes the count and the time since the loss, not
// what failed. So the page's own connection to the node answers the question that matters:
// - The node answers this page (its realtime connection is open) and the signal still fails: the
//   media node is gone, or refuses. The library's own policy, unchanged: ten tries, then the page
//   has the call found again. More tries would only make it later.
// - The node does not answer this page (stopped, draining, or the person's own network is away):
//   after those ten tries, one about every 7 s until 125 s have passed since the loss (an
//   absence of two minutes and a little room). Well under the five minutes after which the media
//   server would have renewed the session's token.
import type { RoomOptions } from 'livekit-client';

/** No try is planned once this much time has passed since the signal was lost. */
export const RETRY_FOR_MS = 125_000;
/** livekit-client 2.26.3's own number of tries (`DefaultReconnectPolicy`, which it does not export). */
export const LIBRARY_TRIES = 10;
/** Its waits after the first, each spread by half; the later ones are `LONG_WAIT_MS`. */
const WAITS_MS = [300, 1_200, 2_700, 4_800];
const LONG_WAIT_MS = 7_000;
const FIRST_SPREAD_MS = 500;

/** One room's policy; `nodeAway`: the page has no open connection to the Yanki node now. */
export function keepTrying(
  nodeAway: () => boolean,
  random: () => number = Math.random,
): NonNullable<RoomOptions['reconnectPolicy']> {
  let wasAway = false;
  return {
    nextRetryDelayInMs({ retryCount, elapsedMs }) {
      // A node that came back since the last question has not yet failed a try: one more.
      const away = nodeAway();
      const nodeFailed = away || wasAway;
      wasAway = away;
      if (retryCount >= LIBRARY_TRIES && (!nodeFailed || elapsedMs >= RETRY_FOR_MS)) return null;
      if (retryCount === 0) return random() * FIRST_SPREAD_MS;
      return Math.round((WAITS_MS[retryCount - 1] ?? LONG_WAIT_MS) * (0.5 + random()));
    },
  };
}
