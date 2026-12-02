// What a seat's answer says when a step did not work, apart from the browser so that tests can pin
// it: which wait ran out and what to try next, read from the library's own account of the wait
// (its call log). The call log quotes locators and elements with their text (a message body, a
// name), so an answer never copies from it: it is only classified, and the answer is built from
// fixed words, the step's own name and names the app's catalogs give (the newest-messages button).

/** The two steps of `thread` (and the hover action it falls back to), each named in an answer. */
export const THREAD_STEPS = {
  click: 'click the reply count under the message',
  hover: "click the message's own button for replying in its thread",
  pane: 'wait for the thread pane to open',
} as const;

/** Why a pointer action or a wait ran out of time, as its call log tells it. */
export type TimeoutKind = 'covered' | 'moving' | 'unseen' | 'waited';

/**
 * The call log's last word on the target decides: a click retries until its time is up, and what
 * stood in the way on the last try is what the agent finds on the screen.
 */
export function timeoutKind(message: string): TimeoutKind {
  const lines = message.split('\n');
  for (let index = lines.length - 1; index >= 0; index -= 1) {
    const line = lines[index] ?? '';
    if (line.includes('intercepts pointer events')) return 'covered';
    if (/element is not stable|element was detached/.test(line)) return 'moving';
    if (/element is not visible|element is outside of the viewport/.test(line)) return 'unseen';
  }
  return 'waited';
}

/**
 * Whether the element that took the click on the last try was the timeline's floating button for
 * the newest messages. The call log describes the hit target by its tag and attributes ("<svg …>
 * from <button … class="… pointer-events-auto shadow-popover">…</button> subtree intercepts
 * pointer events"); that pair of classes is the floating button's own placement in the web
 * client's Timeline.tsx and no other button carries it. Only the classes are looked at, never the
 * text.
 */
export function coveredByNewest(message: string): boolean {
  const lines = message.split('\n');
  for (let index = lines.length - 1; index >= 0; index -= 1) {
    const line = lines[index] ?? '';
    if (line.includes('intercepts pointer events'))
      return /<button\b[^>]*\bpointer-events-auto shadow-popover\b/.test(line);
  }
  return false;
}

/** The time the step had, in whole seconds, when the library says it. */
function seconds(message: string): string {
  const ms = /Timeout (\d+)ms exceeded/.exec(message)?.[1];
  return ms === undefined ? 'in time' : `within ${String(Math.round(Number(ms) / 1000))} s`;
}

/**
 * A step that ran out of time, said in a sentence with what to do. `newest` is the name of the
 * timeline's button for the newest messages when it is shown on the screen (it floats over the
 * timeline's bottom and takes the pointer), null when it is not. The button is named as what lay
 * over the target only when the call log's hit target is that button (coveredByNewest).
 */
export function timeoutAnswer(message: string, newest: string | null): string {
  switch (timeoutKind(message)) {
    case 'covered':
      if (newest !== null && coveredByNewest(message))
        return `the timeline's button for the newest messages ("${newest}") lay over it until the time ran out (${seconds(message)}), so the click never reached it; the button floats over the bottom of the timeline: run scroll down once so that the message moves up from under it (look that it is still on the screen), or click "${newest}" when the message is among the newest, then run the command again`;
      return `something else on the screen lay over it until the time ran out (${seconds(message)}), so the click never reached it (an open menu, a pop-up or a dialog can do that${newest === null ? '' : `, or the timeline's floating button "${newest}"`}): look, press Escape to close what is open, then run the command again`;
    case 'moving':
      return `it kept moving until the time ran out (${seconds(message)}), so the click never landed (arriving messages move the timeline): run the command again`;
    case 'unseen':
      return `it stayed out of sight until the time ran out (${seconds(message)}) (scrolled away, or in a closed panel): look, bring it into view, then run the command again`;
    case 'waited':
      return `what it waited for did not appear ${seconds(message)}: look before you run the command again`;
  }
}

/** A thing `click` found, as its answer names it. */
export interface Candidate {
  readonly role: string;
  /** Its accessible name, already shortened. */
  readonly name: string;
  /** The nearest named box around it ("Lojistik O5 kanalları"), '' when none. */
  readonly context: string;
  /** The landmarks around it, outermost first (`main`, `region "Kanallar"`). */
  readonly landmarks: readonly string[];
  /** Its address without the leading slash, '' when it has none. */
  readonly href: string;
}

/**
 * A candidate in a sentence: role, name, the named box around it and, when `where` (the name
 * matched several things), the landmarks it sits in, so that two equal controls in two places
 * (the teams tree on the left, the team page in the main pane) read apart.
 */
export function sayCandidate(one: Candidate, where: boolean): string {
  const inside = where && one.landmarks.length > 0 ? `, inside ${one.landmarks.join(' › ')}` : '';
  return `${one.role} "${one.name}"${one.context === '' ? '' : ` in "${one.context}"`}${inside}${one.href === '' ? '' : ` (${one.href})`}`;
}

/**
 * What a list of several matches adds when two of them read alike and differ only in where they
 * sit: they are one thing offered in two places, not one row drawn twice. '' otherwise.
 */
export function twoPlacesNote(found: readonly Candidate[]): string {
  for (let first = 0; first < found.length; first += 1)
    for (let second = first + 1; second < found.length; second += 1) {
      const a = found[first];
      const b = found[second];
      if (a === undefined || b === undefined) continue;
      if (
        a.role === b.role &&
        a.name === b.name &&
        a.context === b.context &&
        a.href === b.href &&
        a.landmarks.join(' › ') !== b.landmarks.join(' › ')
      )
        return " Entries that read alike and sit in different regions are the same control offered in two places (a team's channels, for example, are listed in the teams tree on the left and on the team page in the main pane while it is open), not one row drawn twice.";
    }
  return '';
}

/**
 * Why no drawn message matched a command's fragment. `away` is the newest-messages button's name
 * when it is shown (the conversation is scrolled away from its newest messages), else null.
 */
export function notDrawnAnswer(fragment: string, away: string | null): string {
  const scrolled =
    away === null
      ? ''
      : `; this conversation is scrolled away from its newest messages ("${away}" is shown): scroll down or click "${away}" to reach them`;
  return `no message drawn on the screen now has "${fragment}" in its text (the sender's name and the time are not part of the text). Only the messages drawn now count: the one you mean may be above (scroll up shows older ones) or below (scroll down shows newer ones)${scrolled}. A reply in a thread is drawn only in its thread, never in the main timeline: open the thread first with thread <part of its first message>, and the command then finds the reply in the thread pane`;
}
