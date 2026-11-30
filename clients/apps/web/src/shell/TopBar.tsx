import type { CurrentSessionResponse } from '@yanki/core';
import { brand } from '@yanki/tokens';
import { ChevronDown, LogOut } from 'lucide-react';
import { Avatar, Button, Logo, Menu, MenuItem, Spinner, useT } from '../ui/index.ts';
import { ConnectionStatus } from './ConnectionStatus.tsx';
import { shellMessages } from './messages.ts';
import { useSignOut } from './useSignOut.ts';

/** Product, connection state and the account menu (the signed-in user, sign-out). */
export function TopBar({ session }: { session: CurrentSessionResponse }) {
  const t = useT(shellMessages);
  const { busy, signOut } = useSignOut();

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
        <MenuItem icon={<LogOut aria-hidden />} disabled={busy} onSelect={() => void signOut()}>
          {t('signOut')}
        </MenuItem>
      </Menu>
    </header>
  );
}
