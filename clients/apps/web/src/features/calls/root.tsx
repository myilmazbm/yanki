// What the calls chunk draws beside the shell: the ring and the call window, for the running
// session's calls entry. Nothing while the entry is not available (below feature level 5, no
// media on the node): it rings nothing then and holds no call. A meeting's link left in this tab
// (`platform/meetingLink.ts`: by the link's route, a message's body or the new-chat page) is
// opened by a lazy chunk of its own, loaded once calls are available (it follows the links left
// later itself). Where they are not, `meeting/unavailable/` says so and removes the link.
import type { CallProblem, CallResult, CallsState } from '@yanki/core/calls';
import { useCallback, useEffect, useState, useSyncExternalStore } from 'react';
import type { ReactNode } from 'react';
import { browserEnvironment, RingLayer } from './ring/RingLayer.tsx';
import { openCallWindow } from './window.tsx';
import type { RingEnvironment } from './ring/RingLayer.tsx';
import { useCallsSession } from './session.ts';
import type { CallsSession } from './session.ts';

/**
 * `MEETING_LINK_KEY` of `platform/meetingLink.ts`, written out: the first load exports nothing more
 * for this chunk (a test pins the copies).
 */
export const LINK_KEY = 'yanki.meet';

/**
 * A reload in the middle of a call (docs/m5-plan.md P52 a; docs/protocol.md, client rule 5): a page
 * that goes while its call window is open leaves the call's id, the moment, whether the person was
 * past the check and whether the microphone was on in the tab's session storage (`HERE_KEY`,
 * `room/CallRoom.tsx` writes the same names). The reloaded tab finds its seat held by the request
 * of the page it replaced (another device to the entry), takes it back with a join, and its window joins at once as after an
 * answer, the microphone as it was and the camera off, or shows the check again when the page went
 * on it (`RESUMED_KEY` carries what `HERE_KEY` held).
 * Another tab, or a tab that left or was moved out of the call, has no key.
 */
export const HERE_KEY = 'yanki.call.here';
export const RESUMED_KEY = 'yanki.call.resumed';

/**
 * How long after its page went (`HERE_KEY` holds `{ id, at }`, written when the page goes) a tab
 * may still take the seat back, and only when this load is a reload. A tab duplicated or restored
 * after a crash or a restart carries a copy of the session storage but is no reload, or comes too
 * late: it takes nothing from the device the person moved the call to.
 */
export const RELOAD_WINDOW_MS = 60_000;

/** A passing failure of a read or a join is tried once more after this long. */
const RETRY_MS = 1_000;

/**
 * The call this tab's page was in when it was reloaded a moment ago, with the key as written, or
 * null (the key goes then).
 */
function leftByReload(): { readonly id: string; readonly raw: string } | null {
  let raw: string | null;
  try {
    // A take-back another reload cut short: a later join of the call is not one.
    forget(RESUMED_KEY);
    raw = sessionStorage.getItem(HERE_KEY);
  } catch {
    return null; // No session storage: nothing to take back.
  }
  if (raw === null) return null;
  let entry: { id?: unknown; at?: unknown } = {};
  try {
    const parsed: unknown = JSON.parse(raw);
    if (typeof parsed === 'object' && parsed !== null) entry = parsed;
  } catch {
    // Not ours: forgotten below.
  }
  const age = typeof entry.at === 'number' ? Date.now() - entry.at : Number.NaN;
  if (typeof entry.id !== 'string' || !(age >= 0 && age <= RELOAD_WINDOW_MS) || !reloaded()) {
    forget(HERE_KEY);
    return null;
  }
  return { id: entry.id, raw };
}

/** Whether this page load is a reload (the navigation's own type; not a new, restored or back one). */
function reloaded(): boolean {
  try {
    const [entry] = performance.getEntriesByType('navigation') as PerformanceNavigationTiming[];
    return entry?.type === 'reload';
  } catch {
    return false;
  }
}

function forget(key: string): void {
  try {
    sessionStorage.removeItem(key);
  } catch {
    // No session storage: nothing kept.
  }
}

/**
 * The answer of a read or a join, tried once more after a passing failure (no answer, too many
 * requests, a server fault); null when the second try fails for a passing reason too.
 */
async function settled(ask: () => Promise<CallResult>): Promise<CallResult | null> {
  for (let attempt = 0; ; attempt++) {
    const answer = await ask();
    if (answer.ok || !PASSING.has(answer.problem)) return answer;
    if (attempt > 0) return null;
    await new Promise((resolve) => setTimeout(resolve, RETRY_MS));
  }
}

const PASSING: ReadonlySet<CallProblem> = new Set<CallProblem>([
  'network',
  'rate-limited',
  'failed',
]);

export function CallsRoot({ environment }: { readonly environment?: RingEnvironment }) {
  const session = useCallsSession();
  const [browser] = useState(() => environment ?? browserEnvironment());
  if (session === null) return null;
  return <SessionCalls key={session.id} session={session} environment={browser} />;
}

function SessionCalls({
  session,
  environment,
}: {
  readonly session: CallsSession;
  readonly environment: RingEnvironment;
}) {
  const { calls } = session;
  const subscribe = useCallback((listener: () => void) => calls.subscribe(listener), [calls]);
  const read = useCallback(() => calls.getState(), [calls]);
  const state: CallsState = useSyncExternalStore(subscribe, read);
  const [link, setLink] = useState<ReactNode>(null);
  const [attempt, setAttempt] = useState(0);
  const { available } = state;
  useEffect(() => {
    if (!available) return undefined;
    const left = leftByReload();
    if (left === null) return undefined;
    const callId = left.id;
    const run = { live: true };
    void (async () => {
      const read = await settled(() => calls.read(callId));
      // Unmounted meanwhile (or React's second effect run in development): the key stays for the
      // run that follows. A read that failed twice for a passing reason keeps it too: the next
      // reload in time may try again.
      if (!run.live || read === null) return;
      forget(HERE_KEY);
      if (!read.ok || read.call.state !== 'active' || !read.call.elsewhere || !read.call.canJoin)
        return;
      try {
        sessionStorage.setItem(RESUMED_KEY, left.raw);
      } catch {
        // Joined with the check, then.
      }
      const joined = await settled(() => calls.join(callId));
      if (joined?.ok === true) openCallWindow(joined.call);
      else forget(RESUMED_KEY);
    })();
    return () => {
      run.live = false;
    };
  }, [calls, available]);
  // The links' chunk (`meeting/link/`), once calls are available: it opens a link waiting in the tab
  // and every one left later. One that cannot be loaded is tried again when the next link is left
  // (the chunk then opens that one).
  useEffect(() => {
    if (!available) return undefined;
    let live = true;
    const again = (): void => {
      setAttempt((n) => n + 1);
    };
    void import('./meeting/link/link.tsx').then(
      ({ MeetingLinks }) => {
        if (live) setLink(<MeetingLinks calls={calls} />);
      },
      () => {
        if (live) addEventListener(LINK_KEY, again, { once: true });
      },
    );
    return () => {
      live = false;
      removeEventListener(LINK_KEY, again);
    };
  }, [calls, available, attempt]);
  if (!state.available && state.current === null) return link;
  return (
    <>
      <RingLayer calls={calls} context={session.context} environment={environment} />
      {link}
    </>
  );
}
