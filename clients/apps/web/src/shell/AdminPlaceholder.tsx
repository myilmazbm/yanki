import { useT } from '../ui/index.ts';
import { shellMessages } from './messages.ts';
import { MAIN_ID } from './SectionLayout.tsx';

/** The lazily loaded `/admin` chunk until the admin panel arrives (m3-web-teams-search-admin). */
export function AdminPlaceholder() {
  const t = useT(shellMessages);
  return (
    <main id={MAIN_ID} tabIndex={-1} className="flex min-w-0 flex-1 flex-col gap-2 bg-canvas p-6">
      <h1 className="text-xl font-semibold">{t('adminTitle')}</h1>
      <p className="text-md text-fg-muted">{t('adminPlaceholder')}</p>
    </main>
  );
}
