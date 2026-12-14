// A call window for the tests of what opens one (the ring, the surfaces): its Leave takes the
// focus when the person opened the call, as the real window's panel does. The real window
// (`room/`) is tested on its own (call-room.test.tsx).
import { useEffect, useRef } from 'react';
import type { CallWindowProps } from '../../src/features/calls/window.tsx';

export function TestCallWindow({ calls, current, opened }: CallWindowProps) {
  const leave = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (opened > 0) leave.current?.focus();
  }, [opened]);
  if (current.out !== undefined) return null;
  return (
    <button
      ref={leave}
      type="button"
      onClick={() => {
        void calls.leave(current.call.id);
      }}
    >
      Leave
    </button>
  );
}
