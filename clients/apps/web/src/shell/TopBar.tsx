import { useNavigate } from '@tanstack/react-router';
import type { CurrentSessionResponse } from '@yanki/core';
import { useState } from 'react';
import { signOut } from '../features/auth/session.ts';
import { useMessages } from '../platform/i18n.tsx';
import { useServices } from '../platform/services.tsx';
import { ConnectionStatus } from './ConnectionStatus.tsx';
import { shellMessages } from './i18n.ts';

/** Product name, connection state, the signed-in user and sign-out. */
export function TopBar({ session }: { session: CurrentSessionResponse }) {
  const t = useMessages(shellMessages);
  const services = useServices();
  const navigate = useNavigate();
  const [busy, setBusy] = useState(false);

  // Once the sign-out steps ran (engine stopped, local data deleted), the app leaves the shell
  // whatever the server answered; the sign-in page says when the server could not confirm it.
  async function onSignOut() {
    if (busy) return;
    setBusy(true);
    const result = await signOut(services);
    if (result.outcome === 'cancelled') {
      setBusy(false);
      return;
    }
    await navigate({
      to: '/signin',
      search: result.outcome === 'unconfirmed' ? { signout: 'unconfirmed' } : {},
      replace: true,
    });
  }

  return (
    <header className="flex h-12 shrink-0 items-center gap-4 border-b border-neutral-200 bg-white px-4 dark:border-neutral-800 dark:bg-neutral-950">
      <span className="font-semibold">{t.appName}</span>
      <div className="flex-1">
        <ConnectionStatus />
      </div>
      <span aria-label={t.account(session.displayName)} className="text-sm">
        {session.displayName}
      </span>
      <button
        type="button"
        aria-disabled={busy}
        onClick={() => void onSignOut()}
        className="rounded border border-neutral-300 px-2 py-1 text-sm hover:bg-neutral-100 aria-disabled:opacity-50 dark:border-neutral-700 dark:hover:bg-neutral-800"
      >
        {busy ? t.signingOut : t.signOut}
      </button>
    </header>
  );
}
