/**
 * The incoming-call box and the stack that holds it. Presentation only: the caller owns the call,
 * its state and the ring time (it passes the seconds left; nothing here keeps a clock) and the
 * sound; these draw it and keep the keyboard rules.
 *
 * Keyboard and screen readers:
 * - A box never takes the focus: what the person is typing stays where it is.
 * - It announces itself once when it appears (assertive; polite for the quiet variant), naming the
 *   caller, the kind of call and the key below. The remaining time is not in a live region: it
 *   changes every second and is not read on each change.
 * - **Ctrl+Shift+Space** (`isIncomingCallShortcut`; Cmd on a Mac) moves focus from anywhere to the
 *   first box's Answer button; pressed again inside a box, to the next box. Tab moves between the
 *   box's buttons. Escape puts focus back where it was, without answering or declining. When a
 *   box goes away (declined, answered elsewhere, time over) with the focus in it, the focus goes
 *   back there too; a call screen that opens on Answer takes the focus after that.
 * - The stack is a labelled region ("Incoming calls"); each box is a non-modal dialog named by the
 *   caller.
 *
 * Known limit: while a modal dialog is open, it keeps the focus (Radix traps it), so the key does
 * not reach the box; the box stays usable with the pointer. A screen that must answer from there
 * closes the dialog first.
 */
import { Phone, PhoneOff, Video } from 'lucide-react';
import { createContext, use, useEffect, useId, useLayoutEffect, useRef } from 'react';
import type { ReactNode } from 'react';
import { createPortal } from 'react-dom';
import { announce, Avatar, Button, cx, Spinner, useT } from '../index.ts';
import './call.css';
import { callMessages } from './messages.ts';

/** Whether `event` is the key that moves focus to the incoming-call box (Ctrl+Shift+Space). */
export function isIncomingCallShortcut(event: KeyboardEvent): boolean {
  return (
    (event.ctrlKey || event.metaKey) && event.shiftKey && !event.altKey && event.code === 'Space'
  );
}

/** Marks a box, and its first button, for the stack's key. */
const BOX = 'data-incoming-call';
const PRIMARY = 'data-incoming-call-primary';

interface StackContext {
  /** Puts focus back where it was before it entered the stack; `from` holds it now. */
  readonly restoreFocus: (from: HTMLElement) => void;
}

const Stack = createContext<StackContext | null>(null);

export interface IncomingCallStackProps {
  /** The ringing calls' boxes, oldest first: a new call is added below, nothing moves. */
  readonly children: ReactNode;
  /**
   * The region's name (m5-web-ring's addition): default "Incoming calls"; the ring passes another
   * while the stack holds only notes about a call (`IncomingCallNote`).
   */
  readonly label?: string;
  /**
   * The stack holds nothing but notes (a ring answered on another device, a call that is over for
   * this device): it stands below the conversation's header and band, so the header's buttons can
   * be pressed at once.
   */
  readonly belowHeader?: boolean;
}

/**
 * Where the note stands: under the element that carries the anchor name `--yk-call-banner` (the
 * live band's place, directly under the conversation's header, whatever its height), or, with none
 * on the page or in a browser without anchor positioning, under the height of the window's bar and
 * a header.
 */
const BELOW_HEADER =
  'yc:mt-2 yc:top-22 yc:supports-[top:anchor(bottom)]:top-[anchor(--yk-call-banner_bottom,calc(var(--yk-size-control-lg)_+_var(--yk-size-control-lg)))]';

/**
 * Fixed at the top end of the window, above the page (it is rendered into `document.body`, so no
 * scrolling pane clips it). Mount it while at least one call rings; it handles the key.
 */
export function IncomingCallStack({
  children,
  label,
  belowHeader = false,
}: IncomingCallStackProps) {
  const t = useT(callMessages);
  const region = useRef<HTMLElement>(null);
  // The element that had the focus before it entered the stack (by the key, Tab or a click).
  const returnTo = useRef<HTMLElement | null>(null);

  useEffect(() => {
    const element = region.current;
    if (element === null) return;
    const onShortcut = (event: KeyboardEvent): void => {
      if (event.defaultPrevented || !isIncomingCallShortcut(event)) return;
      const boxes = [...element.querySelectorAll<HTMLElement>(`[${BOX}]`)];
      if (boxes.length === 0) return;
      event.preventDefault();
      const current = boxes.findIndex((box) => box.contains(document.activeElement));
      const next = boxes[(current + 1) % boxes.length];
      next?.querySelector<HTMLElement>(`[${PRIMARY}]`)?.focus();
    };
    const onFocusIn = (event: FocusEvent): void => {
      const from = event.relatedTarget;
      if (from instanceof HTMLElement && !element.contains(from)) returnTo.current = from;
    };
    const onEscape = (event: KeyboardEvent): void => {
      if (event.key !== 'Escape' || event.defaultPrevented) return;
      event.preventDefault();
      event.stopPropagation();
      restoreFocus(element, returnTo);
    };
    document.addEventListener('keydown', onShortcut);
    element.addEventListener('focusin', onFocusIn);
    element.addEventListener('keydown', onEscape);
    return () => {
      document.removeEventListener('keydown', onShortcut);
      element.removeEventListener('focusin', onFocusIn);
      element.removeEventListener('keydown', onEscape);
    };
  }, []);

  // Not through `region`: when the whole stack leaves, its ref is cleared before a box's
  // clean-up runs.
  const context: StackContext = {
    restoreFocus: (from) => {
      restoreFocus(from, returnTo);
    },
  };

  return createPortal(
    <section
      ref={region}
      aria-label={label ?? t('incomingRegion')}
      // pointer-events: a modal dialog turns them off on the body; the box stays clickable.
      className={cx(
        'yc:pointer-events-auto yc:fixed yc:inset-x-4 yc:z-(--yk-z-toast) yc:flex yc:max-h-full yc:flex-col yc:gap-2 yc:overflow-y-auto yc:sm:start-auto yc:sm:w-(--yk-layout-dialog-sm)',
        belowHeader ? BELOW_HEADER : 'yc:top-4',
      )}
    >
      <Stack value={context}>{children}</Stack>
    </section>,
    document.body,
  );
}

/**
 * Puts the focus back where it was before it entered the stack; when that element is gone, the
 * focus leaves the stack (to the page) rather than stay on a box that is going away.
 */
function restoreFocus(from: HTMLElement, returnTo: { current: HTMLElement | null }): void {
  const target = returnTo.current;
  returnTo.current = null;
  if (target?.isConnected === true) target.focus();
  else if (document.activeElement instanceof HTMLElement && from.contains(document.activeElement))
    document.activeElement.blur();
}

export interface IncomingCallBoxProps {
  readonly callerName: string;
  /** The group's name for a call in a group; absent for a 1:1 call. */
  readonly conversationName?: string;
  /**
   * The call's media, when the caller knows it; absent: a call of no stated kind ("incoming
   * call", "is calling"), as a call of the M5 contract (it has no audio or video kind).
   */
  readonly media?: 'audio' | 'video';
  /** Seconds the call still rings, from the caller's clock; not shown when absent. */
  readonly remainingSeconds?: number;
  /**
   * The person is already in a call (K8): a smaller box, announced politely; the caller plays no
   * ring.
   */
  readonly quiet?: boolean;
  /** An answer or a refusal is on its way: the buttons ignore presses (they keep focus). */
  readonly busy?: boolean;
  readonly onAnswer: () => void;
  /** Offered for a video call: answer with the camera off. */
  readonly onAnswerWithoutVideo?: () => void;
  readonly onDecline: () => void;
}

/** One ringing call. Put it inside `IncomingCallStack`. */
export function IncomingCallBox({
  callerName,
  conversationName,
  media,
  remainingSeconds,
  quiet = false,
  busy = false,
  onAnswer,
  onAnswerWithoutVideo,
  onDecline,
}: IncomingCallBoxProps) {
  const t = useT(callMessages);
  const stack = use(Stack);
  const box = useRef<HTMLDivElement>(null);
  const id = useId();
  const key = t('shortcutKey');

  const sentence =
    conversationName === undefined
      ? t(
          media === 'video'
            ? 'announceVideo'
            : media === 'audio'
              ? 'announceAudio'
              : 'announceCall',
          { name: callerName, key },
        )
      : t(
          media === 'video'
            ? 'announceGroupVideo'
            : media === 'audio'
              ? 'announceGroupAudio'
              : 'announceGroupCall',
          { name: callerName, conversation: conversationName, key },
        );
  const announcement = quiet ? `${t('announceQuiet')} ${sentence}` : sentence;

  // Once per box: a new remaining time, or a name resolved later, is not announced again.
  const announced = useRef(false);
  useEffect(() => {
    if (announced.current) return;
    announced.current = true;
    announce(announcement, quiet ? 'polite' : 'assertive');
  }, [announcement, quiet]);

  // Leaving with the focus inside (declined, answered elsewhere, time over): put it back. Runs
  // before the box leaves the page, while the focus is still in it.
  // Only on leaving: the stack's re-renders (another call arriving) must not move the focus.
  const latestStack = useRef(stack);
  useLayoutEffect(() => {
    latestStack.current = stack;
  });
  useLayoutEffect(() => {
    const element = box.current;
    return () => {
      if (element?.contains(document.activeElement) === true)
        latestStack.current?.restoreFocus(element);
    };
  }, []);

  const guard = (action: () => void) => () => {
    if (!busy) action();
  };
  const size = quiet ? 'sm' : 'md';
  const kindText = t(
    media === 'video' ? 'incomingVideo' : media === 'audio' ? 'incomingAudio' : 'incomingCall',
  );

  return (
    <div
      ref={box}
      role="dialog"
      aria-labelledby={`${id}-name`}
      aria-describedby={`${id}-kind`}
      {...{ [BOX]: '' }}
      className={cx(
        'yc:flex yc:flex-col yc:rounded-lg yc:border yc:border-line yc:bg-raised yc:text-fg yc:shadow-dialog yc:animate-pop-in',
        quiet ? 'yc:gap-2 yc:p-2' : 'yc:gap-3 yc:p-3',
      )}
    >
      <div className="yc:flex yc:items-center yc:gap-3">
        <Avatar name={callerName} size={quiet ? 'sm' : 'lg'} />
        <div className="yc:flex yc:min-w-0 yc:flex-1 yc:flex-col">
          <p id={`${id}-name`} className="yc:truncate yc:font-semibold">
            {callerName}
          </p>
          <p
            id={`${id}-kind`}
            className="yc:flex yc:min-w-0 yc:items-center yc:gap-1 yc:text-sm yc:text-fg-muted yc:[&_svg]:size-(--yk-size-icon-sm) yc:[&_svg]:shrink-0"
          >
            {media === 'video' ? <Video aria-hidden /> : <Phone aria-hidden />}
            <span className="yc:truncate">
              {conversationName === undefined ? kindText : `${kindText} · ${conversationName}`}
            </span>
          </p>
        </div>
        {remainingSeconds === undefined ? null : (
          <span className="yc:shrink-0 yc:text-sm yc:text-fg-muted yc:tabular-nums">
            {t('remaining', { seconds: Math.max(0, Math.ceil(remainingSeconds)) })}
          </span>
        )}
      </div>
      <div className="yc:flex yc:flex-wrap yc:items-center yc:justify-end yc:gap-2">
        {busy ? <Spinner size="sm" label={t('connecting')} className="yc:me-auto" /> : null}
        <Button
          variant="danger"
          size={size}
          aria-disabled={busy || undefined}
          onClick={guard(onDecline)}
        >
          <PhoneOff aria-hidden className="yc:size-(--yk-size-icon-sm)" />
          {t('decline')}
        </Button>
        {media === 'video' && onAnswerWithoutVideo !== undefined ? (
          <Button
            size={size}
            aria-disabled={busy || undefined}
            onClick={guard(onAnswerWithoutVideo)}
          >
            <Phone aria-hidden className="yc:size-(--yk-size-icon-sm)" />
            {t('answerWithoutVideo')}
          </Button>
        ) : null}
        <Button
          variant="primary"
          size={size}
          aria-disabled={busy || undefined}
          onClick={guard(onAnswer)}
          {...{ [PRIMARY]: '' }}
        >
          {media === 'video' ? (
            <Video aria-hidden className="yc:size-(--yk-size-icon-sm)" />
          ) : (
            <Phone aria-hidden className="yc:size-(--yk-size-icon-sm)" />
          )}
          {t('answer')}
        </Button>
      </div>
      {quiet ? null : <p className="yc:text-xs yc:text-fg-muted">{t('shortcutHint', { key })}</p>}
    </div>
  );
}

export interface IncomingCallNoteProps {
  /** The first line (a call's or a conversation's name); absent: the text alone. */
  readonly title?: string;
  /** What happened, in a sentence ("Answered on another device"). */
  readonly children: ReactNode;
  /** Buttons at the end (close, leave). */
  readonly actions?: ReactNode;
}

/**
 * A short note about a call in the stack (m5-web-ring's addition): what happened to a ring
 * ("answered on another device", a refusal) or the call this device is in. Not a live region and
 * never focused by itself: the caller announces what must be heard.
 */
export function IncomingCallNote({ title, children, actions }: IncomingCallNoteProps) {
  return (
    <div className="yc:flex yc:flex-col yc:gap-2 yc:rounded-lg yc:border yc:border-line yc:bg-raised yc:p-3 yc:text-fg yc:shadow-dialog yc:animate-pop-in">
      {title === undefined ? null : <p className="yc:truncate yc:font-semibold">{title}</p>}
      <p className="yc:text-sm yc:text-fg-muted">{children}</p>
      {actions === undefined ? null : (
        <div className="yc:flex yc:flex-wrap yc:items-center yc:justify-end yc:gap-2">
          {actions}
        </div>
      )}
    </div>
  );
}
