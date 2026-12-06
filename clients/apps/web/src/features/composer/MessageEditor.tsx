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
import { useMentionField } from './useMentionField.ts';

/**
 * Editing one's own message in place (K5, T2): the field opens with the message as shown (an
 * earlier edit still in the queue included) and its mentions as `@Name`; Enter saves, Shift+Enter
 * breaks the line, Escape cancels. Saving queues the edit with the whole new mention list and
 * closes the field: the row shows the new text at once as pending until its event arrives, and
 * "edited" afterwards. Saving an unchanged text sends nothing. A refusal is told near the message.
 */
export function MessageEditor({
  conversationId,
  view,
  onDone,
}: {
  readonly conversationId: string;
  readonly view: MessageView;
  readonly onDone: () => void;
}) {
  const t = useT(composerMessages);
  const words = useT(composerPartMessages);
  const client = useChatClient();
  const failures = useFailureLog();
  const outdated = useOutdated();
  const { maxBodyLength, maxMentionsPerMessage } = useMessageLimits();
  const field = useRef<HTMLTextAreaElement>(null);
  const mention = useMentionField(conversationId, field, {
    body: view.displayBody,
    mentions: view.displayMentions ?? { userIds: [], everyone: false },
  });
  const [error, setError] = useState<string>();
  const hintId = useId();
  const wire = mention.wire();
  const body = normalize(wire.body);
  const over = body.length > maxBodyLength;

  useEffect(() => {
    const element = field.current;
    if (element === null) return;
    element.focus();
    element.setSelectionRange(element.value.length, element.value.length);
  }, []);

  useLayoutEffect(() => {
    const element = field.current;
    if (element === null) return;
    element.style.height = 'auto';
    element.style.height = `${String(element.scrollHeight)}px`;
  }, [mention.text]);

  const save = (): void => {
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
    if (body === view.displayBody && sameMentions(view.displayMentions, wire.mentions)) {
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
    if (mention.onPickerKey(event)) return;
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
        {mention.picker === undefined ? null : (
          <PartBoundary className={MENTION_NOTE}>
            <Suspense fallback={null}>
              <MentionPicker {...mention.picker} />
            </Suspense>
          </PartBoundary>
        )}
        <textarea
          ref={field}
          rows={1}
          {...mention.fieldProps}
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
          {outdated ? t('outdated') : (error ?? words('editHint'))}
        </span>
        <span className="flex-1" />
        <Button size="sm" variant="ghost" onClick={onDone}>
          {words('editCancel')}
        </Button>
        <Button size="sm" variant="primary" onClick={save}>
          {words('editSave')}
        </Button>
      </div>
    </div>
  );
}
