import { useMessages } from '../platform/i18n.tsx';
import { shellMessages } from './i18n.ts';
import { SectionLayout } from './SectionLayout.tsx';

/** The Chat section until its screens arrive (m3-web-nav: the list; m3-web-chat: the timeline). */
export function ChatPlaceholder() {
  const t = useMessages(shellMessages);
  return (
    <SectionLayout
      listLabel={t.navChat}
      list={<p className="p-4 text-sm text-neutral-500">{t.chatListPlaceholder}</p>}
      main={
        <p className="flex h-full items-center justify-center text-sm text-neutral-500">
          {t.chatMainPlaceholder}
        </p>
      }
    />
  );
}
