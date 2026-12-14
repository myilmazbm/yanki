/**
 * The strip at the top of a conversation while a call or meeting runs in it (T11): who is in it,
 * how long it has run, and one action (join, or return to the call for the person already in it).
 * Presentation only: the caller passes the names, the count and the duration as text (it keeps
 * the clock). The strip is not a live region: a duration that changes every second is not read
 * on each change; a screen that wants the call's start announced announces it.
 */
import { Phone, Video } from 'lucide-react';
import { useId } from 'react';
import { Avatar, Button, cx, useFormatters, useT } from '../index.ts';
import './call.css';
import { callMessages } from './messages.ts';

/** Faces drawn before the "+n". */
const SHOWN_FACES = 3;

export interface CallStripProps {
  readonly kind: 'call' | 'meeting';
  /** Display names of (some of) the people in it, in the order to show; the first three are drawn. */
  readonly participants: readonly string[];
  /** How many are in it (may exceed `participants`). */
  readonly count: number;
  /** How long it has run, already formatted ("12:04"); not shown when absent. */
  readonly duration?: string;
  /** The person is in this call (on this or another device): "Return to call" instead of "Join". */
  readonly joined: boolean;
  readonly onAction: () => void;
  /** Joining is on its way: the button ignores presses (and keeps focus). */
  readonly busy?: boolean;
  readonly className?: string;
}

export function CallStrip({
  kind,
  participants,
  count,
  duration,
  joined,
  onAction,
  busy = false,
  className,
}: CallStripProps) {
  const t = useT(callMessages);
  const format = useFormatters();
  const titleId = useId();
  const faces = participants.slice(0, SHOWN_FACES);
  const hidden = Math.max(0, count - faces.length);
  return (
    <section
      aria-labelledby={titleId}
      className={cx(
        'yc:flex yc:flex-wrap yc:items-center yc:gap-x-3 yc:gap-y-1 yc:border-b yc:border-line yc:bg-selected yc:px-4 yc:py-2 yc:text-md yc:text-fg',
        className,
      )}
    >
      <span className="yc:flex yc:items-center yc:gap-2 yc:[&_svg]:size-(--yk-size-icon-md) yc:[&_svg]:shrink-0">
        {kind === 'meeting' ? <Video aria-hidden /> : <Phone aria-hidden />}
        <span id={titleId} className="yc:font-semibold">
          {t(kind === 'meeting' ? 'meetingInProgress' : 'callInProgress')}
        </span>
      </span>
      <span className="yc:flex yc:items-center" aria-hidden>
        {faces.map((name, index) => (
          <span
            key={`${String(index)}:${name}`}
            className="yc:-ms-2 yc:rounded-full yc:border-2 yc:border-surface yc:first:ms-0"
          >
            <Avatar name={name} size="sm" />
          </span>
        ))}
        {hidden > 0 ? (
          <span className="yc:ms-1 yc:text-sm yc:text-fg-muted">
            {t('moreCount', { count: hidden })}
          </span>
        ) : null}
      </span>
      <span className="yc:text-sm yc:text-fg-muted">
        {faces.length === 0 ? null : <span className="yc:sr-only">{format.list(faces)}, </span>}
        {t('people', { count })}
      </span>
      {duration === undefined ? null : (
        <span className="yc:text-sm yc:text-fg-muted yc:tabular-nums">{duration}</span>
      )}
      <Button
        variant="primary"
        size="sm"
        aria-disabled={busy || undefined}
        onClick={() => {
          if (!busy) onAction();
        }}
        className="yc:ms-auto"
      >
        {t(joined ? 'returnToCall' : 'join')}
      </Button>
    </section>
  );
}
