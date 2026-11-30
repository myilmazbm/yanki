import { useNavigate } from '@tanstack/react-router';
import type { CurrentSessionResponse } from '@yanki/core';
import { useEffect } from 'react';
import type { ReactNode } from 'react';
import { useShellGates } from '../platform/lifecycle.ts';
import { useSession } from '../platform/session.ts';
import { Shell } from './Shell.tsx';

/**
 * The signed-in app: the shell inside the registered gates (`platform/lifecycle.ts`), outermost
 * first. When the server ends the session (`endSession`), it leaves for the sign-in page, which
 * says why.
 */
export function AppLayout({ session }: { session: CurrentSessionResponse }) {
  const gates = useShellGates();
  const state = useSession();
  const navigate = useNavigate();
  const ended = state.status === 'signed-out' && state.ended !== undefined;

  useEffect(() => {
    if (!ended) return;
    void navigate({ to: '/signin', replace: true });
  }, [ended, navigate]);

  let content: ReactNode = <Shell session={session} />;
  for (let index = gates.length - 1; index >= 0; index--) {
    const Gate = gates[index];
    if (Gate !== undefined) content = <Gate>{content}</Gate>;
  }
  return content;
}
