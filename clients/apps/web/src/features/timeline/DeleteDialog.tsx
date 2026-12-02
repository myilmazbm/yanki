import type { StoredMessage } from '@yanki/core';
import { useChatClient, useConnectionState, useFailureLog, useOutdated } from '../../data/index.ts';
import { announce, Button, Dialog, DialogClose, useT } from '../../ui/index.ts';
import { timelineActionMessages } from './actions/messages.ts';
import { timelineMessages } from './messages.ts';

/**
 * Deleting asks first (K5). The sender deletes their own message; a moderator (a channel's owner
 * or admin, the owner of its team) removes another's, which the server records in the audit log
 * and which shows "removed by an administrator" in its place. The delete is a queued operation:
 * the row shows the message as deleted at once (the pending layer); a refusal comes back near the
 * message and the row returns to its server state.
 */
export function DeleteDialog({
  open,
  moderator,
  message,
  onOpenChange,
}: {
  readonly open: boolean;
  readonly moderator: boolean;
  readonly message: StoredMessage;
  readonly onOpenChange: (open: boolean) => void;
}) {
  const t = useT(timelineActionMessages);
  const tRow = useT(timelineMessages);
  const client = useChatClient();
  const online = useConnectionState() === 'online';
  const failures = useFailureLog();
  const outdated = useOutdated();
  const confirm = (): void => {
    onOpenChange(false);
    const ref = { messageId: message.id };
    failures.forget(message.conversationId, ref, message.clientMsgId);
    client.deleteMessage(message.conversationId, ref).then(
      () => {
        // Queued while not connected: said as the row's stub says it (P20 (gm)).
        announce(
          online ? t(moderator ? 'removedAnnounce' : 'deletedAnnounce') : tRow('deletingOffline'),
        );
      },
      () => {
        announce(t(outdated ? 'notQueuedOutdated' : 'notQueued'), 'assertive');
      },
    );
  };
  return (
    <Dialog
      open={open}
      onOpenChange={onOpenChange}
      title={t(moderator ? 'removeTitle' : 'deleteTitle')}
      description={t(moderator ? 'removeBody' : 'deleteBody')}
      footer={
        <>
          <DialogClose>
            <Button variant="ghost">{t('cancel')}</Button>
          </DialogClose>
          <Button variant="danger" onClick={confirm}>
            {t(moderator ? 'confirmRemove' : 'confirmDelete')}
          </Button>
        </>
      }
    >
      {null}
    </Dialog>
  );
}
