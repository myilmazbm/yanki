import { useNavigate } from '@tanstack/react-router';
import type { CurrentSessionResponse } from '@yanki/core';
import { brand } from '@yanki/tokens';
import { ChevronDown, LogOut } from 'lucide-react';
import { useState } from 'react';
import { signOutUser } from '../features/auth/session.ts';
import { useServices } from '../platform/services.tsx';
import { Avatar, Button, Logo, Menu, MenuItem, Spinner, useT } from '../ui/index.ts';
import { ConnectionStatus } from './ConnectionStatus.tsx';
import { shellMessages } from './messages.ts';

/** Product, connection state and the account menu (the signed-in user, sign-out). */
export function TopBar({ session }: { session: CurrentSessionResponse }) {
  const t = useT(shellMessages);
  const services = useServices();
  const navigate = useNavigate();
  const [busy, setBusy] = useState(false);

  // Once the sign-out steps ran (engine stopped, local data deleted), the app leaves the shell
  // whatever the server answered; the sign-in page says when the server could not confirm it.
  async function onSignOut() {
    if (busy) return;
    setBusy(true);
    const result = await signOutUser(services);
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
    <header className="flex h-12 shrink-0 items-center gap-4 border-b border-line bg-surface px-3">
      <div className="flex items-center gap-2">
        <Logo decorative className="size-(--yk-size-avatar-sm)" />
        <span className="text-lg font-semibold">{brand.name}</span>
      </div>
      <div className="min-w-0 flex-1">
        <ConnectionStatus />
      </div>
      {busy ? <Spinner size="sm" label={t('signingOut')} /> : null}
      <Menu
        align="end"
        trigger={
          <Button
            variant="ghost"
            aria-label={t('account', { name: session.displayName })}
            aria-disabled={busy}
            className="max-w-64 px-1.5 aria-disabled:opacity-60"
          >
            <Avatar name={session.displayName} size="sm" />
            <span className="truncate text-md font-medium">{session.displayName}</span>
            <ChevronDown aria-hidden className="size-(--yk-size-icon-sm) shrink-0 text-fg-muted" />
          </Button>
        }
      >
        <MenuItem icon={<LogOut aria-hidden />} disabled={busy} onSelect={() => void onSignOut()}>
          {t('signOut')}
        </MenuItem>
      </Menu>
    </header>
  );
}
