import type { ReactNode } from 'react';
import { useMessages } from '../platform/i18n.tsx';
import { shellMessages } from './i18n.ts';

/** Id of the main pane: the shell's "skip to content" link jumps here. */
export const MAIN_ID = 'main';

/**
 * The three panes right of the rail (decision K3): a list, the main pane and, when a section has
 * one open, the side pane (thread panel). Each section's route renders its own content into it.
 */
export function SectionLayout({
  listLabel,
  list,
  main,
  aside,
}: {
  listLabel?: string;
  list: ReactNode;
  main: ReactNode;
  aside?: ReactNode;
}) {
  const t = useMessages(shellMessages);
  return (
    <div className="flex min-h-0 min-w-0 flex-1">
      <section
        aria-label={listLabel ?? t.listLabel}
        className="w-72 shrink-0 overflow-y-auto border-r border-neutral-200 dark:border-neutral-800"
      >
        {list}
      </section>
      <main id={MAIN_ID} tabIndex={-1} className="min-w-0 flex-1 overflow-y-auto">
        {main}
      </main>
      {aside !== undefined && (
        <aside className="w-96 shrink-0 overflow-y-auto border-l border-neutral-200 dark:border-neutral-800">
          {aside}
        </aside>
      )}
    </div>
  );
}
