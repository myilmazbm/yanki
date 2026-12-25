// "Your connection was lost; the call goes on" with the way back (docs/protocol.md P48: a seat
// whose media was away too long is left, a group call or a meeting goes on, and joining again is
// the person's own act). It stands in the call window's place until the person joins or closes it:
// they may come back to the computer long after it woke, and a link's meeting has no band. When the
// call ends meanwhile the entry says so and the window's ordinary note takes over. A lazy chunk
// (`ring/RingLayer.tsx` loads it while a call runs, before a lost connection makes it needed).
import type { CallProblem, CallsClient, CurrentCall } from '@yanki/core/calls';
import { useEffect, useState } from 'react';
import { useConversation, useConversationName } from '../../../data/index.ts';
import { announce, Button, useT } from '../../../ui/index.ts';
import type { IncomingCallNote } from '../../../ui/call/IncomingCall.tsx';
import type { callsMessages } from '../messages.ts';
import type { openCallWindow } from '../window.tsx';
import { droppedMessages } from './messages.ts';

/** Handed over, not imported: an import back into the calls' idle chunk splits that chunk. */
export interface DroppedNoteProps {
  readonly calls: CallsClient;
  readonly current: CurrentCall;
  readonly Note: typeof IncomingCallNote;
  readonly words: typeof callsMessages;
  readonly open: typeof openCallWindow;
}

/** `RESUMED_KEY` of `../root.tsx` and `DEVICE_PREFS_KEY` of `../room/devices.ts` (a test pins them). */
export const REJOIN_KEY = 'yanki.call.resumed';
export const PREFS_KEY = 'yanki.call.devices';

/**
 * The window that joins this call next, from here or from the band, opens with the microphone off:
 * what it was when the connection went is not known here, and it must not come back more open. The
 * check before joining is shown as the person chose it (turned off: joined at once, still muted).
 */
function keepMuted(callId: string): void {
  try {
    const prefs: unknown = JSON.parse(localStorage.getItem(PREFS_KEY) ?? '{}');
    const joined =
      typeof prefs === 'object' && prefs !== null && 'check' in prefs && prefs.check === false;
    sessionStorage.setItem(REJOIN_KEY, JSON.stringify({ id: callId, joined, mic: false }));
  } catch {
    // No storage, no remembered choice either: the check is shown.
  }
}

function problemKey(problem: CallProblem) {
  switch (problem) {
    case 'ended':
    case 'not-found':
      return 'ended';
    case 'full':
    case 'network':
    case 'removed':
      return problem;
    case 'media-unavailable':
    case 'unavailable':
      return 'media';
    case 'rate-limited':
      return 'busy';
    case 'forbidden':
    case 'answered-elsewhere':
    case 'ring-not-allowed':
    case 'failed':
      return 'failed';
  }
}

export function DroppedNote({ calls, current, Note, words, open }: DroppedNoteProps) {
  const t = useT(droppedMessages);
  const tc = useT(words);
  const { id, title, conversationId } = current.call;
  const name = useConversationName(useConversation(conversationId));
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<CallProblem | null>(null);
  const text = problem === null ? tc('outDropped') : t(problemKey(problem));
  useEffect(() => {
    keepMuted(id);
  }, [id]);
  useEffect(() => {
    announce(text, 'polite');
  }, [text]);
  const rejoin = async (): Promise<void> => {
    setBusy(true);
    setProblem(null);
    const result = await calls.join(id);
    setBusy(false);
    if (result.ok) open(result.call);
    else setProblem(result.problem);
  };
  return (
    <Note
      title={title ?? (conversationId === undefined ? tc('untitledCall') : name)}
      actions={
        <>
          <Button
            size="sm"
            onClick={() => {
              calls.dismiss();
            }}
          >
            {tc('dismiss')}
          </Button>
          <Button
            size="sm"
            variant="primary"
            aria-disabled={busy || undefined}
            onClick={() => {
              if (!busy) void rejoin();
            }}
          >
            {t('rejoin')}
          </Button>
        </>
      }
    >
      {text}
    </Note>
  );
}
