import { Outlet } from '@tanstack/react-router';
import type { CurrentSessionResponse } from '@yanki/core';
import { useMessages } from '../platform/i18n.tsx';
import { shellMessages } from './i18n.ts';
import { NavRail } from './NavRail.tsx';
import { ReloadPrompt } from './ReloadPrompt.tsx';
import { MAIN_ID } from './SectionLayout.tsx';
import { TopBar } from './TopBar.tsx';

/** The frame of the signed-in app: top bar, rail and the current section. */
export function Shell({ session }: { session: CurrentSessionResponse }) {
  const t = useMessages(shellMessages);
  return (
    <div className="flex h-screen flex-col bg-white text-neutral-900 dark:bg-neutral-950 dark:text-neutral-100">
      <a
        href={`#${MAIN_ID}`}
        className="sr-only focus:not-sr-only focus:absolute focus:left-2 focus:top-2 focus:z-10 focus:rounded focus:bg-white focus:px-3 focus:py-2 dark:focus:bg-neutral-900"
      >
        {t.skipToContent}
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
