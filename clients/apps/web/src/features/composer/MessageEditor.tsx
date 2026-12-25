import type { MessageView } from '@yanki/core';
import { Suspense, useEffect, useId, useLayoutEffect, useRef, useState } from 'react';
import type { KeyboardEvent } from 'react';
import { useChatClient, useFailureLog, useMessageLimits, useOutdated } from '../../data/index.ts';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { announce, Button, cx, useT } from '../../ui/index.ts';
import { MENTION_NOTE, MentionPicker, normalize, sendErrorReason } from './Composer.tsx';
import { composerMessages } from './messages.ts';
import { composerPartMessages } from './picker/messages.ts';
import { sameMentions } from './mentionText.ts';
import { PickerLoading, useMentionField } from './useMentionField.ts';

/**
 * Editing one's own message in place (K5, T2): the field opens with the message as shown (an
 * earlier edit still in the queue included) and its mentions as `@Name`; Enter saves, Shift+Enter
 * breaks the line, Escape cancels. Saving queues the edit with the whole new mention list and
 * closes the field: the row shows the new text at once as pending until its event arrives, and
 * "edited" afterwards. Saving an unchanged text sends nothing. A refusal is told near the message.
 *
 * A message removed meanwhile cannot be saved: the text stays, to be copied, until the person
 * cancels. What is typed is reported as a draft (`onDraft`; `''` while nothing is changed), and a
 * field that opens with one (`draft`: the person came back to the conversation) takes no focus.
 */
export function MessageEditor({
  conversationId,
  view,
  onDone,
  draft: kept,
  onDraft,
}: {
  readonly conversationId: string;
  readonly view: MessageView;
  readonly onDone: () => void;
  readonly draft?: string | undefined;
  readonly onDraft?: ((draft: string) => void) | undefined;
}) {
  const t = useT(composerMessages);
  const words = useT(composerPartMessages);
  const client = useChatClient();
  const failures = useFailureLog();
  const outdated = useOutdated();
  const { maxBodyLength, maxMentionsPerMessage } = useMessageLimits();
  const field = useRef<HTMLTextAreaElement>(null);
  const mention = useMentionField(
    conversationId,
    field,
    kept === undefined
      ? {
          body: view.displayBody,
          mentions: view.displayMentions ?? { userIds: [], everyone: false },
        }
      : { draft: kept },
  );
  const [cameBack] = useState(kept !== undefined);
  const [error, setError] = useState<string>();
  const hintId = useId();
  const wire = mention.wire();
  const body = normalize(wire.body);
  const over = body.length > maxBodyLength;
  const removed = view.stored?.deletedAt !== undefined || view.pending.includes('delete');
  const unchanged = body === view.displayBody && sameMentions(view.displayMentions, wire.mentions);

  const draft = mention.draft();
  useEffect(() => {
    // Of a removed message nothing more is written down than the person had typed before.
    if (!removed) onDraft?.(unchanged ? '' : draft);
  }, [onDraft, removed, unchanged, draft]);

  const removedNote = words('editRemoved');
  useEffect(() => {
    if (removed) announce(removedNote);
  }, [removed, removedNote]);

  useEffect(() => {
    const element = field.current;
    if (element === null || cameBack) return;
    element.focus();
    element.setSelectionRange(element.value.length, element.value.length);
  }, [cameBack]);

  useLayoutEffect(() => {
    const element = field.current;
    if (element === null) return;
    element.style.height = 'auto';
    element.style.height = `${String(element.scrollHeight)}px`;
  }, [mention.text]);

  const save = (): void => {
    if (removed) return;
    // A file message's caption may be emptied (T10); any other message may not.
    if (body === '' && view.stored?.kind !== 2) {
      setError(words('editEmpty'));
      return;
    }
    if (over) {
      setError(t('tooLong'));
      return;
    }
    if (wire.mentions.userIds.length > maxMentionsPerMessage) {
      setError(t('tooManyMentions', { max: maxMentionsPerMessage }));
      return;
    }
    if (unchanged) {
      onDone();
      return;
    }
    const ref = view.id === undefined ? { clientMsgId: view.clientMsgId } : { messageId: view.id };
    failures.forget(conversationId, ref, view.clientMsgId);
    client.editMessage(conversationId, ref, body, wire.mentions).then(
      () => {
        onDone();
      },
      (failure: unknown) => {
        setError(sendErrorReason(failure) === 'body-too-long' ? t('tooLong') : t('notQueued'));
      },
    );
  };

  const onKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>): void => {
    if (!removed && mention.onPickerKey(event)) return;
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      onDone();
      announce(words('editCancelled'));
      return;
    }
    if (event.key !== 'Enter' || event.shiftKey || event.nativeEvent.isComposing) return;
    event.preventDefault();
    save();
  };

  return (
    <div className="py-1">
      <div
        className={cx(
          'relative rounded-lg border bg-canvas px-3 py-2 focus-within:border-accent',
          over || error !== undefined ? 'border-danger' : 'border-line-strong',
        )}
      >
        {mention.picker === undefined || removed ? null : (
          <PartBoundary className={MENTION_NOTE}>
            <Suspense fallback={<PickerLoading handleRef={mention.picker.handleRef} />}>
              <MentionPicker {...mention.picker} />
            </Suspense>
          </PartBoundary>
        )}
        <textarea
          ref={field}
          rows={1}
          {...mention.fieldProps}
          {...(removed ? { 'aria-expanded': false } : {})}
          readOnly={removed}
          onChange={(event) => {
            mention.fieldProps.onChange(event);
            if (error !== undefined) setError(undefined);
          }}
          onKeyDown={onKeyDown}
          aria-label={words('editLabel')}
          aria-describedby={hintId}
          aria-invalid={over || error !== undefined}
          className="max-h-48 w-full resize-none overflow-y-auto bg-transparent text-md outline-none"
        />
      </div>
      <div className="mt-1 flex flex-wrap items-center gap-2 text-xs">
        <span id={hintId} className={error === undefined ? 'text-fg-muted' : 'text-danger-fg'}>
          {/* Out of date: nothing can be queued any more, so never "try again". */}
          {removed ? removedNote : outdated ? t('outdated') : (error ?? words('editHint'))}
        </span>
        <span className="flex-1" />
        <Button size="sm" variant="ghost" onClick={onDone}>
          {words('editCancel')}
        </Button>
        <Button size="sm" variant="primary" disabled={removed} onClick={save}>
          {words('editSave')}
        </Button>
      </div>
    </div>
  );
}
