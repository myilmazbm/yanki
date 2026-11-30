import { useNavigate } from '@tanstack/react-router';
import { useState } from 'react';
import { signOutUser } from '../features/auth/session.ts';
import { useServices } from '../platform/services.tsx';

/**
 * The user's sign-out from inside the app (the account menu, the error screen of a failed
 * sign-in step). Once the sign-out steps ran (engine stopped, local data deleted), the app leaves
 * for the sign-in page whatever the server answered; the page says what happened: signed out, the
 * server could not confirm it, or a step failed and something may be left in this browser.
 */
export function useSignOut(): { readonly busy: boolean; readonly signOut: () => Promise<void> } {
  const services = useServices();
  const navigate = useNavigate();
  const [busy, setBusy] = useState(false);

  async function signOut() {
    if (busy) return;
    setBusy(true);
    const result = await signOutUser(services);
    if (result.outcome === 'cancelled') {
      setBusy(false);
      return;
    }
    await navigate({
      to: '/signin',
      search: {
        signout: result.outcome === 'unconfirmed' ? 'unconfirmed' : 'done',
        ...('stepError' in result ? { cleanup: 'incomplete' as const } : {}),
      },
      replace: true,
    });
  }

  return { busy, signOut };
}
