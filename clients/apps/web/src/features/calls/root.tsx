// What the calls chunk draws beside the shell: the ring and the call window, for the running
// session's calls entry. Nothing while the entry is not available (below feature level 5, no
// media on the node): it rings nothing then and holds no call. A meeting's link left in this tab
// (`platform/meetingLink.ts`: by the link's route, a message's body or the new-chat page) is
// opened by a lazy chunk of its own, loaded once calls are available (it follows the links left
// later itself). Where they are not, `meeting/unavailable/` says so and removes the link.
import type { CallsState } from '@yanki/core/calls';
import { useCallback, useEffect, useState, useSyncExternalStore } from 'react';
import type { ReactNode } from 'react';
import { browserEnvironment, RingLayer } from './ring/RingLayer.tsx';
import type { RingEnvironment } from './ring/RingLayer.tsx';
import { useCallsSession } from './session.ts';
import type { CallsSession } from './session.ts';

/**
 * `MEETING_LINK_KEY` of `platform/meetingLink.ts`, written out: the first load exports nothing more
 * for this chunk (a test pins the copies).
 */
export const LINK_KEY = 'yanki.meet';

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
