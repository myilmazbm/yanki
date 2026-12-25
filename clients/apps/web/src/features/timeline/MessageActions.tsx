import { FEATURE_LEVEL_M3 } from '@yanki/core';
import type { MessageView, StoredMessage } from '@yanki/core';
import { Link, MessageSquareReply, MoreHorizontal, Pencil, Trash2, Users } from 'lucide-react';
import { Suspense, use, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { useConversation, useFeatureLevel, useMessageLimits } from '../../data/index.ts';
import { formatMessageLink } from '../../data/messageLink.ts';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { announce, IconButton, Menu, MenuItem, MenuSeparator, useT } from '../../ui/index.ts';
import { timelineActionMessages } from './actions/messages.ts';
import { deleteDialogPart } from './parts.ts';
import { isModerator, withinEditWindow } from './permissions.ts';
import { LiveReactionDetail, openRowDialog } from './RowDialog.tsx';
import type { DialogState } from './RowDialog.tsx';
import { isEditableKind, isKnownKind } from './rows.ts';
import { MessageSlotsContext } from './slots.ts';

const DeleteDialog = deleteDialogPart.Component;

/** What the row does when an action is chosen (its editor lives in the row). */
export interface RowActionHandlers {
  readonly onEdit: () => void;
  /** A dialog of the message opened or closed: the row keeps its actions while one is open. */
  readonly onDialogChange: (open: boolean) => void;
  /** A menu or picker opened or closed: the row keeps its actions shown while one is open. */
  readonly onOpenChange: (open: boolean) => void;
}

/**
 * The actions of a stored message, shown while the row is hovered or has the focus: add a
 * reaction, reply in the thread, and the menu (edit, delete or remove as a moderator, who reacted,
 * copy the message's link). Below feature level 3 the M3 actions are absent (the core would hold
 * them in the queue until the server announces level 3; the menu offers what works now). Each
 * control has its name; the menu is the kit's (arrow keys, Escape returns the focus).
 */
export function MessageActions({
  conversationId,
  view,
  message,
  own,
  tabIndex,
  handlers,
}: {
  readonly conversationId: string;
  readonly view: MessageView;
  readonly message: StoredMessage;
  readonly own: boolean;
  readonly tabIndex: number;
  readonly handlers: RowActionHandlers;
}) {
  const t = useT(timelineActionMessages);
  const slots = use(MessageSlotsContext);
  const m3 = useFeatureLevel() >= FEATURE_LEVEL_M3;
  const conversation = useConversation(conversationId);
  const limits = useMessageLimits();
  const deleted = message.deletedAt !== undefined || view.pending.includes('delete');
  const known = isKnownKind(message.kind);
  const moderator = m3 && !own && isModerator(conversation);
  const archived = conversation?.archived === true;
  const ReactButton = slots.ReactButton;
  const openThread = slots.openThread;
  const root = message.parentId === undefined;
  // A call card is never edited (the server answers FORBIDDEN); it is deleted, reacted to and
  // replied to like any message (docs/protocol.md "Arama kartı ve konuşmada süren arama").
  const editable = own && isEditableKind(message.kind) && !deleted;
  // The clock when the actions appeared (they mount on hover or focus, so it is fresh).
  const [shownAt] = useState(Date.now);
  const group = useRef<HTMLDivElement>(null);
  const ReactionDetail = slots.ReactionDetail;
  const editOpen = withinEditWindow(message, limits, shownAt);

  const copyLink = (): void => {
    const link = formatMessageLink(window.location.origin, {
      conversationId,
      messageId: message.id,
      seq: message.seq,
      parentId: message.parentId,
    });
    navigator.clipboard.writeText(link).then(
      () => {
        announce(t('linkCopied'));
      },
      () => {
        announce(t('linkCopyFailed'), 'assertive');
      },
    );
  };

  const ask = (draw: (state: DialogState) => ReactNode): void => {
    openRowDialog({
      conversationId,
      from: group.current,
      onOpenChange: handlers.onDialogChange,
      draw,
    });
  };

  return (
    <div
      ref={group}
      role="group"
      aria-label={t('actionsLabel')}
      className="flex items-center gap-0.5 rounded-md border border-line bg-raised p-0.5 shadow-popover"
    >
      {m3 && !deleted && known && !archived && ReactButton !== undefined ? (
        // The control is a lazy part of its own (the shell's slot): a failed load leaves its note
        // here, the other actions stay.
        <PartBoundary className="w-max max-w-72 px-1">
          <Suspense fallback={null}>
            <ReactButton
              conversationId={conversationId}
              view={view}
              tabIndex={tabIndex}
              onOpenChange={handlers.onOpenChange}
            />
          </Suspense>
        </PartBoundary>
      ) : null}
      {/* An archived conversation refuses a reply like any send ("Gönderim (M3)": the archive
          step); a thread with replies stays open to read through its summary under the root. */}
      {m3 && root && !archived && openThread !== undefined ? (
        <IconButton
          label={t('replyInThread')}
          icon={<MessageSquareReply aria-hidden />}
          size="sm"
          tabIndex={tabIndex}
          onClick={() => {
            openThread(message.id);
          }}
        />
      ) : null}
      <Menu
        align="end"
        onOpenChange={handlers.onOpenChange}
        trigger={
          <IconButton
            label={t('moreActions')}
            icon={<MoreHorizontal aria-hidden />}
            size="sm"
            tabIndex={tabIndex}
          />
        }
      >
        {m3 && editable && !archived ? (
          <MenuItem icon={<Pencil aria-hidden />} disabled={!editOpen} onSelect={handlers.onEdit}>
            {editOpen ? t('edit') : t('editWindowPassed')}
          </MenuItem>
        ) : null}
        {m3 && view.displayReactions.length > 0 && !deleted && ReactionDetail !== undefined ? (
          <MenuItem
            icon={<Users aria-hidden />}
            onSelect={() => {
              ask((props) => <LiveReactionDetail Detail={ReactionDetail} view={view} {...props} />);
            }}
          >
            {t('showReactions')}
          </MenuItem>
        ) : null}
        <MenuItem icon={<Link aria-hidden />} onSelect={copyLink}>
          {t('copyLink')}
        </MenuItem>
        {/* An archived conversation refuses every delete over the wire ("Silme (M3)": the archive
            step; only the org admin's removal through the admin API skips it, P20 (l)). */}
        {(own || moderator) && !deleted && !archived ? (
          <>
            <MenuSeparator />
            <MenuItem
              icon={<Trash2 aria-hidden />}
              danger
              onSelect={() => {
                ask((props) => <DeleteDialog moderator={!own} message={message} {...props} />);
              }}
            >
              {own ? t('delete') : t('removeAsModerator')}
            </MenuItem>
          </>
        ) : null}
      </Menu>
    </div>
  );
}
