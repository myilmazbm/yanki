import { MessagesSquare } from 'lucide-react';
import { useT } from '../ui/index.ts';
import { shellMessages } from './messages.ts';
import { SectionLayout } from './SectionLayout.tsx';

/** The Chat section until its screens arrive (m3-web-nav: the list; m3-web-chat: the timeline). */
export function ChatPlaceholder() {
  const t = useT(shellMessages);
  return (
    <SectionLayout
      listLabel={t('navChat')}
      list={<p className="p-4 text-sm text-fg-muted">{t('chatListPlaceholder')}</p>}
      main={
        <div className="flex h-full flex-col items-center justify-center gap-3 p-6 text-fg-muted">
          <MessagesSquare aria-hidden className="size-(--yk-size-control-lg)" />
          <p className="text-md">{t('chatMainPlaceholder')}</p>
        </div>
      }
    />
  );
}
