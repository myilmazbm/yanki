// The call window's frame, in the idle calls chunk (registered by `calls.lazy.tsx` in place of the
// stand-in): what must hold even before the window's code is here, or when it could not be
// loaded. The desktop shell is told this device is in a call (the updater waits, the tray's Quit
// asks) and the call is left on the shell's `leave` (the application ends in a moment). The
// window itself (`CallRoom.tsx`) and the media library (`media.ts`) are two lazy chunks of their
// own, both loaded when a call opens; until they are here the frame shows the call's name and
// Leave, and if they cannot be loaded it says so, offers to try again, and Leave still works.
import type { CallOutReason } from '@yanki/core/calls';
import { Suspense, useEffect } from 'react';
import { useConversation, useConversationName } from '../../../data/index.ts';
import { desktopSetInCall, onDesktopCall } from '../../../platform/desktopCall.ts';
import { lazyPart } from '../../../shell/lazyPart.ts';
import { PartBoundary } from '../../../shell/PartBoundary.tsx';
import { Button, useT } from '../../../ui/index.ts';
import { IncomingCallNote } from '../../../ui/call/IncomingCall.tsx';
import { callsMessages } from '../messages.ts';
import type { CallWindowProps } from '../window.tsx';

/** The window and the media library load together (two chunks, side by side). */
export const callRoomPart = lazyPart<CallWindowProps>('CallRoom', async () => {
  const [room] = await Promise.all([import('./CallRoom.tsx'), import('./media.ts')]);
  return room.CallRoom;
});

export function CallWindowFrame(props: CallWindowProps) {
  const { calls, current } = props;
  const id = current.call.id;
  const inCall = current.out === undefined;

  // The shell's word: the updater waits and the tray's Quit asks while this device is in a call.
  useEffect(() => {
    if (!inCall) return undefined;
    desktopSetInCall(id);
    return () => {
      desktopSetInCall(null);
    };
  }, [id, inCall]);

  // The application ends in a moment (Quit, the session's end): leave first.
  useEffect(() => {
    if (!inCall) return undefined;
    return onDesktopCall((event) => {
      if (event.action === 'leave') void calls.leave(id);
    });
  }, [calls, id, inCall]);

  const Room = callRoomPart.Component;
  return (
    <PartBoundary key={id} keep={<FrameNote {...props} failed />}>
      <Suspense fallback={<FrameNote {...props} failed={false} />}>
        <Room {...props} />
      </Suspense>
    </PartBoundary>
  );
}

/** Why this device is out of its call, in a sentence (the calls catalog). */
export function outText(
  out: CallOutReason,
): 'outEnded' | 'outDropped' | 'outNotMember' | 'outElsewhere' | 'outRemoved' | 'outSignedOut' {
  switch (out) {
    case 'dropped':
      return 'outDropped';
    case 'not-member':
      return 'outNotMember';
    case 'elsewhere':
      return 'outElsewhere';
    case 'removed':
      return 'outRemoved';
    case 'signed-out':
      return 'outSignedOut';
    case 'ended':
      return 'outEnded';
  }
}

/** The call's name and Leave, while the window loads or after it could not. */
function FrameNote({ calls, current, failed }: CallWindowProps & { readonly failed: boolean }) {
  const t = useT(callsMessages);
  const view = useConversation(current.call.conversationId);
  const name = useConversationName(view);
  const title =
    current.call.title ?? (current.call.conversationId === undefined ? t('untitledCall') : name);
  if (current.out !== undefined)
    return (
      <IncomingCallNote
        title={title}
        actions={
          <Button
            size="sm"
            onClick={() => {
              calls.dismiss();
            }}
          >
            {t('dismiss')}
          </Button>
        }
      >
        {t(outText(current.out))}
      </IncomingCallNote>
    );
  return (
    <IncomingCallNote
      title={title}
      actions={
        <Button
          variant="danger"
          size="sm"
          onClick={() => {
            void calls.leave(current.call.id);
          }}
        >
          {t('roomLeave')}
        </Button>
      }
    >
      {t(failed ? 'roomFailed' : 'roomOpening')}
    </IncomingCallNote>
  );
}
