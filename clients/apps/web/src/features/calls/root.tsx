// What the calls chunk draws beside the shell: the ring and the call window, for the running
// session's calls entry. Nothing while the entry is not available (below feature level 5, no
// media on the node): it rings nothing then and holds no call. A meeting's link that the link's
// route left in this tab (`meeting/route.ts`) is opened by a lazy chunk of its own.
import type { CallsState } from '@yanki/core/calls';
import { useCallback, useEffect, useState, useSyncExternalStore } from 'react';
import type { ReactNode } from 'react';
import { browserEnvironment, RingLayer } from './ring/RingLayer.tsx';
import type { RingEnvironment } from './ring/RingLayer.tsx';
import { useCallsSession } from './session.ts';
import type { CallsSession } from './session.ts';

/**
 * `MEETING_LINK_KEY` of `meeting/route.ts`, written out: importing the route's module from here
 * splits the first load (a test pins the two).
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
  useEffect(() => {
    try {
      if (sessionStorage.getItem(LINK_KEY) === null) return;
    } catch {
      return;
    }
    // A chunk that cannot be loaded leaves the link where it is (the next session start tries).
    void import('./meeting/link/link.tsx').then(
      ({ MeetingLinkHost }) => {
        setLink(
          <MeetingLinkHost
            calls={calls}
            onDone={() => {
              setLink(null);
            }}
          />,
        );
      },
      () => undefined,
    );
  }, [calls]);
  if (!state.available && state.current === null) return link;
  return (
    <>
      <RingLayer calls={calls} context={session.context} environment={environment} />
      {link}
    </>
  );
}
