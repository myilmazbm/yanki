import { useNavigate, useRouter } from '@tanstack/react-router';
import type { CurrentSessionResponse } from '@yanki/core';
import { useEffect } from 'react';
import type { ReactNode } from 'react';
import { useShellGates } from '../platform/lifecycle.ts';
import { useSession } from '../platform/session.ts';
import { Shell } from './Shell.tsx';

/**
 * The signed-in app: the shell inside the registered gates (`platform/lifecycle.ts`), outermost
 * first. When the server ends the session (`endSession`), it leaves for the sign-in page, which
 * says why and comes back to the current page after the next sign-in.
 */
export function AppLayout({ session }: { session: CurrentSessionResponse }) {
  const gates = useShellGates();
  const state = useSession();
  const navigate = useNavigate();
  const router = useRouter();
  const ended = state.status === 'signed-out' && state.ended !== undefined;

  useEffect(() => {
    if (!ended) return;
    // Back to the same page after signing in again, as the session guard does.
    void navigate({
      to: '/signin',
      search: { redirect: router.state.location.href },
      replace: true,
    });
  }, [ended, navigate, router]);

  let content: ReactNode = <Shell session={session} />;
  for (let index = gates.length - 1; index >= 0; index--) {
    const Gate = gates[index];
    if (Gate !== undefined) content = <Gate>{content}</Gate>;
  }
  return content;
}
