import type { MessageView } from '@yanki/core';
import type { Translate } from '@yanki/i18n';
import { AlertCircle, X } from 'lucide-react';
import { useCallback } from 'react';
import {
  useFailureLog,
  useOperationFailure,
  useOperationFailureListener,
} from '../../data/index.ts';
import type { FailureNote as Note } from '../../data/index.ts';
import { announce, IconButton, useT } from '../../ui/index.ts';
import type tr from './i18n.tr.ts';
import { timelineMessages } from './messages.ts';

/** The sentence of a failed edit, delete or reaction (also what is announced). */
export function failureText(t: Translate<typeof tr>, note: Note): string {
  const reason = t(reasonOf(note));
  switch (note.kind) {
    case 'edit':
      return t('failedEdit', { reason });
    case 'delete':
      return t('failedDelete', { reason });
    case 'addReaction':
    case 'removeReaction':
    case 'send':
      return t('failedReaction', { reason });
  }
}

type Reason =
  'opForbidden' | 'opNotFound' | 'opTooLong' | 'opTooManyReactions' | 'opInvalid' | 'opOther';

function reasonOf(note: Note): Reason {
  switch (note.code) {
    case 'ERROR_CODE_FORBIDDEN':
      return 'opForbidden';
    case 'ERROR_CODE_NOT_FOUND':
      return 'opNotFound';
    case 'ERROR_CODE_LIMIT_EXCEEDED':
      return note.kind === 'addReaction' ? 'opTooManyReactions' : 'opTooLong';
    case 'ERROR_CODE_INVALID_FRAME':
    case 'ERROR_CODE_CONFLICT':
      return 'opInvalid';
    default:
      return 'opOther';
  }
}

/**
 * A refused edit, delete or reaction, told near its message (T14 rule 5): the operation has left
 * the queue and the row is back at its server state; the note stays until dismissed or until a
 * new change of that message is queued.
 */
export function FailureNote({
  conversationId,
  view,
  tabIndex,
}: {
  readonly conversationId: string;
  readonly view: MessageView;
  readonly tabIndex: number;
}) {
  const t = useT(timelineMessages);
  const log = useFailureLog();
  const note = useOperationFailure(conversationId, view.id, view.clientMsgId);
  if (note === undefined) return null;
  return (
    <div className="mt-1 flex items-center gap-2 text-xs text-danger-fg">
      <AlertCircle aria-hidden className="size-(--yk-size-icon-sm) shrink-0" />
      <span className="min-w-0 flex-1">{failureText(t, note)}</span>
      <IconButton
        label={t('dismiss')}
        icon={<X aria-hidden />}
        size="sm"
        tabIndex={tabIndex}
        onClick={() => {
          log.dismiss(note);
        }}
      />
    </div>
  );
}

/**
 * Announces every refused edit, delete or reaction once, while a conversation is on screen (the
 * shell mounts one): screen reader users hear what the row shows.
 */
export function OperationFailureAnnouncer() {
  const t = useT(timelineMessages);
  const listener = useCallback(
    (note: Note) => {
      announce(failureText(t, note), 'assertive');
    },
    [t],
  );
  useOperationFailureListener(listener);
  return null;
}
