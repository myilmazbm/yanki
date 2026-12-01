import { Link, Outlet, useNavigate, useParams } from '@tanstack/react-router';
import { useOptionalChatClient } from '@yanki/hooks';
import { MessagesSquare, Search, SquarePen } from 'lucide-react';
import { useEffect, useState } from 'react';
import { useConversation, useConversationIds } from '../../data/index.ts';
import { SectionLayout } from '../../shell/SectionLayout.tsx';
import { IconButton, Spinner, useT } from '../../ui/index.ts';
import { ConversationList } from './ConversationList.tsx';
import { useConversationName } from './conversation.ts';
import { JumpDialog } from './JumpDialog.tsx';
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
  return <SectionLayout listLabel={t('listLabel')} list={<ChatList />} main={<Outlet />} />;
}

/**
 * Ctrl+K (Cmd+K on a Mac) opens "Go to a chat" anywhere in the section, except while typing: in a
 * text field (the writing field among them) the key is left to the field, which may bind it.
 */
function useJumpShortcut(open: () => void): void {
  useEffect(() => {
    function onKeyDown(event: KeyboardEvent) {
      if (event.key !== 'k' && event.key !== 'K') return;
      if (!(event.ctrlKey || event.metaKey) || event.altKey || event.shiftKey) return;
      if (event.defaultPrevented || isEditable(event.target)) return;
      event.preventDefault();
      open();
    }
    window.addEventListener('keydown', onKeyDown);
    return () => {
      window.removeEventListener('keydown', onKeyDown);
    };
  }, [open]);
}

function isEditable(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false;
  if (target.isContentEditable) return true;
  if (target instanceof HTMLTextAreaElement || target instanceof HTMLSelectElement) return true;
  if (!(target instanceof HTMLInputElement)) return false;
  return !['button', 'checkbox', 'radio', 'submit', 'reset', 'range', 'color', 'file'].includes(
    target.type,
  );
}

function ChatList() {
  const t = useT(sidebarMessages);
  const navigate = useNavigate();
  const ids = useConversationIds();
  const [jumping, setJumping] = useState(false);
  useJumpShortcut(() => {
    setJumping(true);
  });
  return (
    <div className="flex h-full flex-col">
      <div className="flex h-12 shrink-0 items-center gap-1 px-3">
        <h2 className="min-w-0 flex-1 truncate text-lg font-semibold">{t('listTitle')}</h2>
        <IconButton
          label={t('jumpTo')}
          aria-keyshortcuts="Control+K"
          icon={<Search aria-hidden />}
          size="sm"
          onClick={() => {
            setJumping(true);
          }}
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
      <JumpDialog open={jumping} onOpenChange={setJumping} />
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

/**
 * `/chat/$conversationId` until the timeline (m3-web-chat) takes the main pane: the conversation's
 * name. The lead puts the timeline's component on this route when the two packages meet.
 */
export function ConversationPane() {
  const t = useT(sidebarMessages);
  const { conversationId } = useParams({ from: '/_app/chat/$conversationId' });
  const view = useConversation(conversationId);
  const name = useConversationName(view);
  return (
    <div className="flex h-full flex-col">
      <h1 className="flex h-12 shrink-0 items-center border-b border-line px-4 text-lg font-semibold">
        {view === undefined ? t('conversationPending') : name}
      </h1>
    </div>
  );
}
