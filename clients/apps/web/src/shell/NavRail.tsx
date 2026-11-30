import { Link } from '@tanstack/react-router';
import { useMessages } from '../platform/i18n.tsx';
import { shellMessages } from './i18n.ts';
import { navEntries } from './nav.ts';

/** The narrow rail on the left. */
export function NavRail({ isOrgAdmin }: { isOrgAdmin: boolean }) {
  const t = useMessages(shellMessages);
  const entries = navEntries.filter((entry) => entry.adminOnly !== true || isOrgAdmin);
  return (
    <nav
      aria-label={t.navLabel}
      className="w-20 shrink-0 border-r border-neutral-200 bg-neutral-50 dark:border-neutral-800 dark:bg-neutral-900"
    >
      <ul className="flex flex-col gap-1 p-2">
        {entries.map((entry) => (
          <li key={entry.id}>
            {entry.to === undefined ? (
              <span
                aria-disabled="true"
                title={t.comingSoon}
                className="block rounded px-1 py-2 text-center text-xs text-neutral-400 dark:text-neutral-600"
              >
                {entry.label(t)}
              </span>
            ) : (
              <Link
                to={entry.to}
                activeOptions={{ exact: entry.to === '/' }}
                className="block rounded px-1 py-2 text-center text-xs text-neutral-700 hover:bg-neutral-200 data-[status=active]:bg-indigo-100 data-[status=active]:font-semibold data-[status=active]:text-indigo-800 dark:text-neutral-300 dark:hover:bg-neutral-800 dark:data-[status=active]:bg-indigo-950 dark:data-[status=active]:text-indigo-200"
              >
                {entry.label(t)}
              </Link>
            )}
          </li>
        ))}
      </ul>
    </nav>
  );
}
