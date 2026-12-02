import { Link, Outlet, useNavigate } from '@tanstack/react-router';
import { useOptionalChatClient } from '@yanki/hooks';
import { MessagesSquare, Search, SquarePen } from 'lucide-react';
import { useConversationIds } from '../../data/index.ts';
import { GroupDetailsProvider } from '../../shell/groupDetails.tsx';
import { SectionLayout } from '../../shell/SectionLayout.tsx';
import { IconButton, Spinner, useT } from '../../ui/index.ts';
import { ConversationList } from './ConversationList.tsx';
import { JUMP_SHORTCUTS, requestJump } from './JumpShortcut.tsx';
import { sidebarMessages } from './messages.ts';

/**
 * The Chat section (`/chat`): the conversation list in the list pane, the open conversation in
 * the main pane (the child route). Without a running chat client (no data layer in this build or
 * test) it shows a calm pending state instead of failing.
 */
export function ChatSection() {
  const t = useT(sidebarMessages);
  const client = useOptionalChatClient();
  if (client === null) {
    return (
      <SectionLayout
        listLabel={t('listLabel')}
        list={<Spinner size="sm" label={t('notReady')} className="m-4" />}
        main={null}
      />
    );
  }
  // A group's details open from its row's menu and from its header (P20 (ge)).
  return (
    <GroupDetailsProvider>
      <SectionLayout listLabel={t('listLabel')} list={<ChatList />} main={<Outlet />} />
    </GroupDetailsProvider>
  );
}

function ChatList() {
  const t = useT(sidebarMessages);
  const navigate = useNavigate();
  const ids = useConversationIds();
  return (
    <div className="flex h-full flex-col">
      <div className="flex h-12 shrink-0 items-center gap-1 px-3">
        <h2 className="min-w-0 flex-1 truncate text-lg font-semibold">{t('listTitle')}</h2>
        <IconButton
          label={t('jumpTo')}
          aria-keyshortcuts={JUMP_SHORTCUTS}
          icon={<Search aria-hidden />}
          size="sm"
          // The dialog and its shortcuts (Ctrl+K, Ctrl+G; every section) are a shell gate's.
          onClick={requestJump}
        />
        <IconButton
          label={t('newChat')}
          icon={<SquarePen aria-hidden />}
          size="sm"
          onClick={() => {
            void navigate({ to: '/chat/new' });
          }}
        />
      </div>
      {ids.length === 0 ? (
        <div className="flex flex-col items-start gap-2 p-4 text-sm text-fg-muted">
          <p>{t('empty')}</p>
          <Link to="/chat/new" className="text-accent-fg underline">
            {t('emptyAction')}
          </Link>
        </div>
      ) : (
        <ConversationList label={t('listLabel')} />
      )}
    </div>
  );
}

/** `/chat`: nothing open yet. */
export function NoConversation() {
  const t = useT(sidebarMessages);
  return (
    <div className="flex h-full flex-col items-center justify-center gap-3 p-6 text-fg-muted">
      <MessagesSquare aria-hidden className="size-(--yk-size-control-lg)" />
      <p className="text-md">{t('chooseConversation')}</p>
    </div>
  );
}
