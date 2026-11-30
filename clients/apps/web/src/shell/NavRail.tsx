import { Link } from '@tanstack/react-router';
import { useT } from '../ui/index.ts';
import { shellMessages } from './messages.ts';
import { navEntries } from './nav.ts';

const entryClass =
  'flex w-full flex-col items-center gap-1 rounded-md px-1 py-2 text-xs [&_svg]:size-(--yk-size-icon-md)';

/**
 * The narrow rail on the left: icon and name of each section. Its links are ordinary tab stops
 * (a handful of them, as in the products users know); the current one is marked for screen
 * readers (`aria-current`) and drawn with the selected fill and a bar, not by colour alone.
 */
export function NavRail({ isOrgAdmin }: { isOrgAdmin: boolean }) {
  const t = useT(shellMessages);
  const entries = navEntries.filter((entry) => entry.adminOnly !== true || isOrgAdmin);
  return (
    <nav
      aria-label={t('navLabel')}
      className="w-(--yk-layout-rail) shrink-0 border-e border-line bg-sunken"
    >
      <ul className="flex flex-col gap-1 p-1.5">
        {entries.map((entry) => {
          const Icon = entry.icon;
          return (
            <li key={entry.id}>
              {entry.to === undefined ? (
                <span className={`${entryClass} text-fg-muted opacity-60`}>
                  <Icon aria-hidden />
                  {t(entry.label)}
                  <span className="sr-only">, {t('comingSoon')}</span>
                </span>
              ) : (
                <Link
                  to={entry.to}
                  activeOptions={{ exact: entry.to === '/' }}
                  className={`${entryClass} text-fg hover:bg-hover data-[status=active]:font-semibold data-[status=active]:text-accent-fg data-[status=active]:selected-row`}
                >
                  <Icon aria-hidden />
                  {t(entry.label)}
                </Link>
              )}
            </li>
          );
        })}
      </ul>
    </nav>
  );
}
