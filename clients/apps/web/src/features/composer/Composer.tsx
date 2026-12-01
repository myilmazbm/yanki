import { SendHorizontal } from 'lucide-react';
import { useEffect, useId, useLayoutEffect, useRef, useState } from 'react';
import type { ChangeEvent, KeyboardEvent } from 'react';
import {
  useChatClient,
  useConnectionState,
  useConversation,
  useMessageLimits,
  useSelfId,
} from '../../data/index.ts';
import { cx, IconButton, useFormatters, useT } from '../../ui/index.ts';
import { DRAFT_SAVE_DELAY_MS, drafts } from './drafts.ts';
import { composerMessages } from './messages.ts';

/** The counter appears when this share of the length limit is used. */
const COUNTER_FROM = 0.9;

/**
 * The writing field of a conversation. Enter sends, Shift+Enter breaks the line. What is written
 * is kept as a draft per conversation (switching and reloading keep it). Sending works while the
 * connection is down: the message is queued durably and the timeline shows it as pending until the
 * server stores it. The typing signal goes out through the client, which applies M2's rule (at
 * most every 3 s, only after the conversation's `Focus` was acknowledged).
 */
export function Composer({ conversationId }: { conversationId: string }) {
  const self = useSelfId();
  if (self === null) return null;
  return <Field key={`${self}:${conversationId}`} conversationId={conversationId} self={self} />;
}

function Field({ conversationId, self }: { conversationId: string; self: string }) {
  const t = useT(composerMessages);
  const format = useFormatters();
  const client = useChatClient();
  const view = useConversation(conversationId);
  const { maxBodyLength } = useMessageLimits();
  const online = useConnectionState() === 'online';
  const [text, setText] = useState(() => drafts.read(self, conversationId));
  const [error, setError] = useState<string>();
  const field = useRef<HTMLTextAreaElement>(null);
  const counterId = useId();
  const hintId = useId();

  // The draft: written shortly after typing stops, and when the field goes away.
  const latest = useRef(text);
  useEffect(() => {
    latest.current = text;
    const timer = window.setTimeout(() => {
      drafts.write(self, conversationId, text, Date.now());
    }, DRAFT_SAVE_DELAY_MS);
    return () => {
      window.clearTimeout(timer);
    };
  }, [self, conversationId, text]);
  useEffect(
    () => () => {
      drafts.write(self, conversationId, latest.current, Date.now());
    },
    [self, conversationId],
  );

  // The field grows with its text up to its maximum height (then it scrolls).
  useLayoutEffect(() => {
    const element = field.current;
    if (element === null) return;
    element.style.height = 'auto';
    element.style.height = `${String(element.scrollHeight)}px`;
  }, [text]);

  const archived = view?.archived === true;
  // Not in the store (still on its way, unknown, or the user was removed): nothing can be sent
  // there; the timeline says why. What is written stays as the draft.
  const closed = archived || view === undefined;
  const body = normalize(text);
  const over = body.length > maxBodyLength;
  const showCounter = body.length >= maxBodyLength * COUNTER_FROM;

  const send = (): void => {
    if (body === '' || over || closed) return;
    setText('');
    setError(undefined);
    drafts.write(self, conversationId, '', Date.now());
    client.send(conversationId, body).catch((failure: unknown) => {
      // Not queued: the text comes back so nothing the user wrote is lost.
      setText((current) => (current === '' ? text : current));
      setError(sendErrorReason(failure) === 'body-too-long' ? t('tooLong') : t('notQueued'));
    });
  };

  const onKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>): void => {
    // Enter while an input method composes a word belongs to the input method.
    if (event.key !== 'Enter' || event.shiftKey || event.nativeEvent.isComposing) return;
    event.preventDefault();
    send();
  };

  const onChange = (event: ChangeEvent<HTMLTextAreaElement>): void => {
    const next = event.target.value;
    setText(next);
    if (error !== undefined) setError(undefined);
    if (next.trim() !== '' && next.length > text.length) client.typing(conversationId);
  };

  const describedBy = [showCounter ? counterId : '', hintId].filter((id) => id !== '').join(' ');
  return (
    <div className="border-t border-line bg-surface px-4 pt-2 pb-3">
      <div
        className={cx(
          'flex items-end gap-2 rounded-lg border bg-canvas px-3 py-2 focus-within:border-accent',
          over || error !== undefined ? 'border-danger' : 'border-line-strong',
        )}
      >
        {/* Extension point: the formatting, mention and attachment controls of later waves. */}
        <div data-composer-extensions className="contents" />
        <textarea
          ref={field}
          rows={1}
          value={text}
          disabled={closed}
          onChange={onChange}
          onKeyDown={onKeyDown}
          aria-label={t('fieldLabel')}
          aria-describedby={describedBy}
          aria-invalid={over}
          placeholder={archived ? t('archived') : t('placeholder')}
          className="max-h-48 min-h-(--yk-size-control-sm) flex-1 resize-none overflow-y-auto bg-transparent text-md outline-none placeholder:text-fg-muted disabled:cursor-not-allowed"
        />
        <IconButton
          label={t('send')}
          icon={<SendHorizontal aria-hidden />}
          variant="primary"
          size="sm"
          disabled={body === '' || over || closed}
          onClick={send}
        />
      </div>
      <div className="mt-1 flex min-h-(--yk-size-icon-sm) items-center justify-between gap-2 text-xs text-fg-muted">
        <span id={hintId} className={error === undefined ? '' : 'text-danger-fg'}>
          {error ?? (archived ? t('archived') : online ? t('hint') : t('offlineHint'))}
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
function sendErrorReason(failure: unknown): string | undefined {
  if (!(failure instanceof Error) || failure.name !== 'YankiSendError') return undefined;
  const { reason } = failure as Error & { reason?: unknown };
  return typeof reason === 'string' ? reason : undefined;
}

/** What is sent: trailing whitespace and leading blank lines dropped, indentation kept. */
export function normalize(text: string): string {
  return text.replace(/^(?:[ \t]*\n)+/, '').trimEnd();
}
