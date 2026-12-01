import type { Translate } from '@yanki/i18n';
import { AlertCircle, X } from 'lucide-react';
import { useEffect, useRef } from 'react';
import { useFailureLog } from '../../data/index.ts';
import type { FailureNote as Note } from '../../data/index.ts';
import { announce, IconButton, useT } from '../../ui/index.ts';
import type tr from './actions/i18n.tr.ts';
import { timelineActionMessages } from './actions/messages.ts';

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
 * (Loaded on first use, with its texts: a row at rest has no note.) A refused edit, delete or
 * reaction, told near its message (T14 rule 5): the operation has left
 * the queue and the row is back at its server state; the note stays until dismissed or until a
 * new change of that message is queued. The list reads the conversation's notes once and hands
 * each row its own (`useOperationFailures`, `latestFailure`): no subscription per row.
 */
export function FailureNote({
  note,
  tabIndex,
}: {
  readonly note: Note;
  readonly tabIndex: number;
}) {
  const t = useT(timelineActionMessages);
  const log = useFailureLog();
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
 * Announces the refused edits, deletes and reactions the first-load announcer collected
 * (`FailureAnnouncer.tsx`), each once, in order: screen reader users hear what the row shows.
 */
export function FailureAnnouncements({ notes }: { readonly notes: readonly Note[] }) {
  const t = useT(timelineActionMessages);
  const announced = useRef(0);
  useEffect(() => {
    for (const note of notes) {
      if (note.serial <= announced.current) continue;
      announced.current = note.serial;
      announce(failureText(t, note), 'assertive');
    }
  }, [notes, t]);
  return null;
}
