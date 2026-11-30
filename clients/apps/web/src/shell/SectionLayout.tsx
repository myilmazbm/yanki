import type { ReactNode } from 'react';
import { useT } from '../ui/index.ts';
import { shellMessages } from './messages.ts';

/** Id of the main pane: the shell's "skip to content" link jumps here. */
export const MAIN_ID = 'main';

/**
 * The three panes right of the rail (decision K3): a list, the main pane and, when a section has
 * one open, the side pane (thread panel). Each section's route renders its own content into it.
 * A keyboard-navigated list inside `list` uses the kit's `useListNavigation` and spreads its
 * `getListProps()` on the list element (P16 (d)).
 */
export function SectionLayout({
  listLabel,
  list,
  main,
  aside,
  asideLabel,
}: {
  listLabel?: string;
  list: ReactNode;
  main: ReactNode;
  aside?: ReactNode;
  asideLabel?: string;
}) {
  const t = useT(shellMessages);
  return (
    <div className="flex min-h-0 min-w-0 flex-1">
      <section
        aria-label={listLabel ?? t('listLabel')}
        className="w-(--yk-layout-list) shrink-0 overflow-y-auto border-e border-line bg-surface"
      >
        {list}
      </section>
      <main id={MAIN_ID} tabIndex={-1} className="min-w-0 flex-1 overflow-y-auto bg-canvas">
        {main}
      </main>
      {aside === undefined ? null : (
        <aside
          {...(asideLabel === undefined ? {} : { 'aria-label': asideLabel })}
          className="w-(--yk-layout-panel) shrink-0 overflow-y-auto border-s border-line bg-surface"
        >
          {aside}
        </aside>
      )}
    </div>
  );
}
