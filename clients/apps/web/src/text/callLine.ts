import type { Translate } from '@yanki/i18n';
import type textCatalog from './i18n.tr.ts';

// A call card (M5) as words. Its own module, apart from the body parser (`plainText.ts`): a card
// has no body, and what draws it needs nothing of the parser.

/**
 * `MessageKind.CALL` (docs/protocol.md "Arama kartı ve konuşmada süren arama"). The numbers below
 * are the wire's (`api/proto/yanki/v1/frames.proto`); the web app does not depend on the generated
 * package (a manifest change), so they are written here as `FILE_KIND` is (the core stores them as
 * numbers; `test/timeline/call-card.test.tsx` pins every one).
 */
export const CALL_KIND = 3;
/** `CallKind.MEETING`; `DIRECT` (1) and `GROUP` (2) are both "a call". */
const CALL_MEETING = 3;
/** `CallOutcome`. */
const CALL_COMPLETED = 1;
const MISSED = 2;
const DECLINED = 3;
const CANCELLED = 4;
const CALL_FAILED = 5;

/** The card of a call message (`StoredMessage.call`), as far as its line reads it. */
export interface CallCardFacts {
  readonly kind: number;
  readonly outcome: number;
  readonly durationSeconds?: number;
}

/**
 * A call card as one line (M5): "Call, 12 min", "Call, not answered", "Meeting, 45 min". The one
 * short form of a card, used by the timeline's row, the chat list's last line and every other place
 * that shows a message as a string. It tells about the call, never about the reader. A card this
 * build cannot read (no card: deleted or stored by an older build; an unknown kind or outcome)
 * reads as a plain "Call". `long` spells the duration's units out (a screen reader's sentence).
 */
export function callLine(
  words: Translate<typeof textCatalog>,
  card: CallCardFacts | undefined,
  long = false,
): string {
  const call = words('callCall');
  if (card === undefined || card.kind < 1 || card.kind > CALL_MEETING) return call;
  const what = card.kind === CALL_MEETING ? words('callMeeting') : call;
  const lasted = card.durationSeconds;
  let how: string;
  switch (card.outcome) {
    case CALL_COMPLETED:
      // A call active for less than a second carries no duration (the wire leaves 0 out).
      how = durationText(words, lasted ?? 0, long);
      break;
    case MISSED:
      how = words('callMissed');
      break;
    case DECLINED:
      how = words('callDeclined');
      break;
    case CANCELLED:
      how = words('callCancelled');
      break;
    case CALL_FAILED:
      how =
        lasted === undefined
          ? words('callFailed')
          : words('callCut', { duration: durationText(words, lasted, long) });
      break;
    default:
      return what;
  }
  return words('callLine', { what, how });
}

/**
 * A duration as the application writes one: seconds under a minute, then minutes and seconds,
 * from an hour on hours and minutes; a zero second part is left out ("12 min", "1 h 5 min").
 */
export function durationText(
  words: Translate<typeof textCatalog>,
  totalSeconds: number,
  long = false,
): string {
  const total = Math.max(0, Math.floor(totalSeconds));
  const part = (unit: 'seconds' | 'minutes' | 'hours', count: number): string =>
    long ? words(unit, { count }) : words(`${unit}Short`, { count });
  const [first, second] =
    total < 60
      ? [part('seconds', total), 0]
      : total < 3600
        ? [part('minutes', Math.floor(total / 60)), total % 60]
        : [part('hours', Math.floor(total / 3600)), Math.floor((total % 3600) / 60)];
  if (second === 0) return first;
  return words('durationJoin', {
    first,
    second: part(total < 3600 ? 'seconds' : 'minutes', second),
  });
}
