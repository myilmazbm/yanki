import { useMessages } from '../platform/i18n.tsx';
import { shellMessages } from './i18n.ts';
import { MAIN_ID } from './SectionLayout.tsx';

/** The lazily loaded `/admin` chunk until the admin panel arrives (m3-web-teams-search-admin). */
export function AdminPlaceholder() {
  const t = useMessages(shellMessages);
  return (
    <main id={MAIN_ID} tabIndex={-1} className="min-w-0 flex-1 space-y-2 p-6">
      <h1 className="text-lg font-semibold">{t.adminTitle}</h1>
      <p className="text-sm text-neutral-500">{t.adminPlaceholder}</p>
    </main>
  );
}
