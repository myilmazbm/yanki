// What the calls chunk draws beside the shell: the ring and the call window, for the running
// session's calls entry. Nothing while the entry is not available (below feature level 5, no
// media on the node): it rings nothing then and holds no call.
import type { CallsState } from '@yanki/core/calls';
import { useCallback, useState, useSyncExternalStore } from 'react';
import { browserEnvironment, RingLayer } from './ring/RingLayer.tsx';
import type { RingEnvironment } from './ring/RingLayer.tsx';
import { useCallsSession } from './session.ts';
import type { CallsSession } from './session.ts';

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
  if (!state.available && state.current === null) return null;
  return <RingLayer calls={calls} context={session.context} environment={environment} />;
}
