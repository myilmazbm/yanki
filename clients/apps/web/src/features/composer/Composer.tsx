import { SendHorizontal } from 'lucide-react';
import { Suspense, useEffect, useId, useLayoutEffect, useRef, useState } from 'react';
import type { ChangeEvent, KeyboardEvent } from 'react';
import {
  useChatClient,
  useConnectionState,
  useConversation,
  useDrafts,
  useFeatureLevel,
  useM3Gate,
  useMessageLimits,
  useOutdated,
  useSelfId,
} from '../../data/index.ts';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { cx, IconButton, useFormatters, useT } from '../../ui/index.ts';
import {
  AttachButton,
  filesTrayPart,
  pasteFiles,
  sendFiles,
  useFilesWanted,
} from '../../files/index.ts';
import { fromDraft, putBack, toDraft } from './mentionText.ts';
import type { FieldText } from './mentionText.ts';
import { composerMessages } from './messages.ts';
import { mentionPickerPart } from './parts.ts';
import { PickerLoading, useMentionField } from './useMentionField.ts';

/**
 * The mention picker loads when `@` is first typed, or on idle (out of the first load). When it
 * cannot be loaded the boundary's note takes the picker's place; the field and what is typed in
 * it stay.
 */
export const MentionPicker = mentionPickerPart.Component;
/** The files of the field's sets (lazy: drawn once files were given in this page). */
const FilesTray = filesTrayPart.Component;
/** The place of the picker's note: where the picker opens, above the field. */
export const MENTION_NOTE =
  'absolute inset-x-0 bottom-full mb-1 rounded-md border border-line bg-raised p-2 shadow-popover';

/** The counter appears when this share of the length limit is used. */
const COUNTER_FROM = 0.9;

/**
 * The field on the page per draft key: a text that comes back (a failed send, a file set given up)
 * goes to the field the person sees, which may be a newer one than the field that sent it (leaving
 * and coming back mounts a new field).
 */
const liveFields = new Map<string, (returned: FieldText) => void>();

/**
 * The writing field of a conversation, or of a thread when `parentId` names its root (the thread
 * panel's field: the reply is sent with its parent, and nothing of the main timeline moves). Enter
 * sends, Shift+Enter breaks the line, `@` offers people to mention. What is written is kept as a
 * draft per conversation and per thread (switching and reloading keep it), in the user's local
 * store (`useDrafts`): it goes with the local data and no other user sees it. Sending works while
 * the connection is down: the message is queued durably and shown as pending until the server
 * stores it. The typing signal goes out through the client, which applies M2's rule (at most every
 * 3 s, only after the conversation's `Focus` was acknowledged).
 */
export function Composer({
  conversationId,
  parentId,
}: {
  conversationId: string;
  parentId?: string | undefined;
}) {
  const self = useSelfId();
  if (self === null) return null;
  return (
    <Field
      key={`${self}:${conversationId}:${parentId ?? ''}`}
      conversationId={conversationId}
      parentId={parentId}
    />
  );
}

function Field({
  conversationId,
  parentId,
}: {
  conversationId: string;
  parentId: string | undefined;
}) {
  const t = useT(composerMessages);
  const format = useFormatters();
  const client = useChatClient();
  const view = useConversation(conversationId);
  const { maxBodyLength, maxMentionsPerMessage } = useMessageLimits();
  const gate = useM3Gate();
  const m3 = gate === 'open';
  const outdated = useOutdated();
  const online = useConnectionState() === 'online';
  const drafts = useDrafts();
  const draftKey = parentId === undefined ? conversationId : `${conversationId}/${parentId}`;
  const field = useRef<HTMLTextAreaElement>(null);
  const mention = useMentionField(conversationId, field, { draft: drafts?.get(draftKey) ?? '' });
  const [error, setError] = useState<string>();
  // The field holds files that go when the person sends (T12): files alone are a message.
  const [hasFiles, setHasFiles] = useState(false);
  const filesWanted = useFilesWanted();
  const m4 = useFeatureLevel() >= 4;
  const counterId = useId();
  const hintId = useId();
  const { text } = mention;
  const wire = mention.wire();

  // The draft follows the field, as the field's own text with its picked people (a memory write;
  // the drafts' store is written shortly after). Not the wire form: a restored draft must not turn
  // token-shaped text the user typed into a mention.
  const draft = mention.draft();
  useEffect(() => {
    drafts?.set(draftKey, draft);
  }, [drafts, draftKey, draft]);

  // Whether this field is still on the page (a send's failure may come after the user left).
  const mounted = useRef(false);
  const putBackNow = useRef(mention.putBack);
  useLayoutEffect(() => {
    putBackNow.current = mention.putBack;
  });
  useEffect(() => {
    mounted.current = true;
    const own = (returned: FieldText): void => {
      putBackNow.current(returned);
    };
    liveFields.set(draftKey, own);
    return () => {
      mounted.current = false;
      if (liveFields.get(draftKey) === own) liveFields.delete(draftKey);
    };
  }, [draftKey]);

  // The field grows with its text up to its maximum height (then it scrolls).
  useLayoutEffect(() => {
    const element = field.current;
    if (element === null) return;
    element.style.height = 'auto';
    element.style.height = `${String(element.scrollHeight)}px`;
  }, [text]);

  const archived = view?.archived === true;
  // A reply needs the server's feature level 3 (it would wait in the queue until then); the reason
  // is told only when a node announced a lower level, not while no level is known yet.
  const noThreads = parentId !== undefined && !m3;
  // Not in the store (still on its way, unknown, or the user was removed): nothing can be sent
  // there; the timeline says why. What is written stays as the draft. An out-of-date tab queues
  // nothing: the text stays readable (and can be copied) until the reload.
  const closed = archived || view === undefined || noThreads || outdated;
  const body = normalize(wire.body);
  const over = body.length > maxBodyLength;
  const tooManyMentions = wire.mentions.userIds.length > maxMentionsPerMessage;
  const showCounter = body.length >= maxBodyLength * COUNTER_FROM;

  const target = { conversationId, parentId };
  const send = (): void => {
    if (over || closed) return;
    if (tooManyMentions) {
      setError(t('tooManyMentions', { max: maxMentionsPerMessage }));
      return;
    }
    const mentions = wire.mentions;
    const listed = mentions.everyone || mentions.userIds.length > 0;
    const sent = { text, picked: mention.picked };
    // Not sent after all: the text comes back so nothing the user wrote is lost, above what was
    // typed since, in the field of this conversation or thread now on the page (a newer one when
    // the user left and came back). With none on the page it goes to the draft, where the field
    // finds it on return. `false`: this field is gone (it says nothing more).
    const back = (): boolean => {
      if (body === '') return mounted.current;
      const live = liveFields.get(draftKey);
      if (live !== undefined) live(sent);
      else {
        const kept = putBack(sent, fromDraft(drafts?.get(draftKey) ?? ''));
        drafts?.set(draftKey, toDraft(kept.text, kept.picked));
      }
      return mounted.current;
    };
    // The field's files go with the text (T12); a failed one keeps everything where it is.
    const files = sendFiles(target, { caption: body, ...(listed ? { mentions } : {}), back });
    if (files === null || (!files && body === '')) return;
    mention.setText('');
    setError(undefined);
    if (files) return;
    const extras = {
      ...(parentId === undefined ? {} : { parentId }),
      ...(listed ? { mentions } : {}),
    };
    client.send(conversationId, body, undefined, extras).catch((failure: unknown) => {
      // Not queued (the local write may fail after the user started the next message).
      if (back())
        setError(sendErrorReason(failure) === 'body-too-long' ? t('tooLong') : t('notQueued'));
    });
  };

  const onKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>): void => {
    if (mention.onPickerKey(event)) return;
    // Enter while an input method composes a word belongs to the input method.
    if (event.key !== 'Enter' || event.shiftKey || event.nativeEvent.isComposing) return;
    event.preventDefault();
    send();
  };

  const onChange = (event: ChangeEvent<HTMLTextAreaElement>): void => {
    const next = event.target.value;
    mention.fieldProps.onChange(event);
    if (error !== undefined) setError(undefined);
    if (next.trim() !== '' && next.length > text.length) client.typing(conversationId);
  };

  const describedBy = [showCounter ? counterId : '', hintId].filter((id) => id !== '').join(' ');
  const threadsReason = gate === 'closed' ? t('threadsUnavailable') : '';
  const placeholder = outdated
    ? t('outdated')
    : archived
      ? t('archived')
      : noThreads
        ? threadsReason
        : parentId === undefined
          ? t('placeholder')
          : t('replyPlaceholder');
  // Out of date wins over any earlier error: nothing can be queued any more, so no "try again".
  const hint = outdated
    ? t('outdated')
    : (error ??
      (archived
        ? t('archived')
        : noThreads
          ? threadsReason
          : online
            ? m3
              ? t('hintMentions')
              : t('hint')
            : t('offlineHint')));
  return (
    <div className="border-t border-line bg-surface px-4 pt-2 pb-3">
      {filesWanted ? (
        <PartBoundary className="mb-2">
          <Suspense fallback={null}>
            <FilesTray target={target} onFiles={setHasFiles} />
          </Suspense>
        </PartBoundary>
      ) : null}
      <div
        className={cx(
          'relative flex items-end gap-2 rounded-lg border bg-canvas px-3 py-2 focus-within:border-accent',
          over || error !== undefined ? 'border-danger' : 'border-line-strong',
        )}
      >
        {mention.picker === undefined ? null : (
          <PartBoundary className={MENTION_NOTE}>
            <Suspense fallback={<PickerLoading handleRef={mention.picker.handleRef} />}>
              <MentionPicker {...mention.picker} />
            </Suspense>
          </PartBoundary>
        )}
        {m4 && !closed ? <AttachButton target={target} label={t('attach')} /> : null}
        <textarea
          ref={field}
          rows={1}
          {...mention.fieldProps}
          disabled={closed && !outdated}
          readOnly={outdated}
          onChange={onChange}
          onKeyDown={onKeyDown}
          onPaste={(event) => {
            if (m4 && !closed) pasteFiles(event, target);
          }}
          aria-label={parentId === undefined ? t('fieldLabel') : t('replyLabel')}
          aria-describedby={describedBy}
          aria-invalid={over}
          placeholder={placeholder}
          className="max-h-48 min-h-(--yk-size-control-sm) flex-1 resize-none overflow-y-auto bg-transparent text-md outline-none placeholder:text-fg-muted disabled:cursor-not-allowed"
        />
        <IconButton
          label={parentId === undefined ? t('send') : t('sendReply')}
          icon={<SendHorizontal aria-hidden />}
          variant="primary"
          size="sm"
          disabled={(body === '' && !hasFiles) || over || closed}
          onClick={send}
        />
      </div>
      <div className="mt-1 flex min-h-(--yk-size-icon-sm) items-center justify-between gap-2 text-xs text-fg-muted">
        <span id={hintId} className={error === undefined ? '' : 'text-danger-fg'}>
          {hint}
        </span>
        {showCounter ? (
          <span id={counterId} className={over ? 'font-semibold text-danger-fg' : ''}>
            {t('counter', {
              used: format.number(body.length, 'integer'),
              max: format.number(maxBodyLength, 'integer'),
            })}
          </span>
        ) : null}
      </div>
    </div>
  );
}

/**
 * `YankiSendError.reason` without importing the core: the engine is a lazy chunk, out of the first
 * load (the class is identified by its name).
 */
export function sendErrorReason(failure: unknown): string | undefined {
  if (!(failure instanceof Error) || failure.name !== 'YankiSendError') return undefined;
  const { reason } = failure as Error & { reason?: unknown };
  return typeof reason === 'string' ? reason : undefined;
}

/** What is sent: trailing whitespace and leading blank lines dropped, indentation kept. */
export function normalize(text: string): string {
  return text.replace(/^(?:[ \t]*\n)+/, '').trimEnd();
}
