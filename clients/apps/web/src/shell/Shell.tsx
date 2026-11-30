import { Outlet } from '@tanstack/react-router';
import type { CurrentSessionResponse } from '@yanki/core';
import { useEffect } from 'react';
import { useT } from '../ui/index.ts';
import { takeShellFocusRequest } from './focus.ts';
import { shellMessages } from './messages.ts';
import { NavRail } from './NavRail.tsx';
import { ReloadPrompt } from './ReloadPrompt.tsx';
import { MAIN_ID } from './SectionLayout.tsx';
import { TopBar } from './TopBar.tsx';

/** The frame of the signed-in app: top bar, rail and the current section. */
export function Shell({ session }: { session: CurrentSessionResponse }) {
  const t = useT(shellMessages);
  useEffect(() => {
    if (!takeShellFocusRequest()) return;
    const active = document.activeElement;
    if (active === null || active === document.body) document.getElementById(MAIN_ID)?.focus();
  }, []);
  return (
    <div className="flex h-dvh flex-col bg-canvas text-fg">
      <a
        href={`#${MAIN_ID}`}
        className="sr-only focus:not-sr-only focus:absolute focus:start-2 focus:top-2 focus:z-(--yk-z-popover) focus:rounded-md focus:border focus:border-line focus:bg-raised focus:px-3 focus:py-2 focus:shadow-popover"
      >
        {t('skipToContent')}
      </a>
      <TopBar session={session} />
      <ReloadPrompt />
      <div className="flex min-h-0 flex-1">
        <NavRail isOrgAdmin={session.isOrgAdmin} />
        <Outlet />
      </div>
    </div>
  );
}
