/**
 * Screen reader announcements through two live regions that exist for the page's lifetime:
 * `polite` waits for the reader to finish ("3 new messages", "Saved"); `assertive` interrupts
 * and is for what the user must hear now ("Connection lost"). Callable from any code, React or
 * not. The regions are created by `initUi()`, before the first announcement: a region inserted
 * together with its text is often not read.
 */

export type Politeness = 'polite' | 'assertive';

interface Region {
  readonly element: HTMLElement;
  timer: ReturnType<typeof setTimeout> | undefined;
}

let regions: Readonly<Record<Politeness, Region>> | undefined;

function createRegion(politeness: Politeness): Region {
  const element = document.createElement('div');
  element.setAttribute('aria-live', politeness);
  element.setAttribute('aria-atomic', 'true');
  if (politeness === 'polite') element.setAttribute('role', 'status');
  element.dataset.announcer = politeness;
  // Visually hidden, still read. Inline style: the regions do not depend on the stylesheet.
  Object.assign(element.style, {
    position: 'absolute',
    width: '1px',
    height: '1px',
    margin: '-1px',
    padding: '0',
    overflow: 'hidden',
    clipPath: 'inset(50%)',
    whiteSpace: 'nowrap',
    border: '0',
  });
  document.body.append(element);
  return { element, timer: undefined };
}

/** Creates the live regions once. */
export function mountAnnouncer(): void {
  if (regions?.polite.element.isConnected === true) return;
  regions = { polite: createRegion('polite'), assertive: createRegion('assertive') };
}

/** A message is placed this long after the region was emptied. */
const PLACE_DELAY_MS = 50;
/**
 * Both regions empty themselves this long after a message was placed (P20 (gc), extended to the
 * assertive region): a reader who browses to the end of the page later does not read an old event
 * ("Message deleted.", "Connection lost.") as the current state, and the sentence is not left in
 * the page as text for ever. Emptying is not itself spoken: a live region announces additions and
 * text changes, not removals, unless it asks for them (`aria-relevant`, default "additions text";
 * MDN, "ARIA live regions"). The delay is React Aria's live announcer's (7 s for either
 * politeness): long enough for a reader to have spoken the sentence, including an assertive one
 * that interrupted another.
 */
export const CLEAR_DELAY_MS = 7_000;

/**
 * Announces `message`. The region is emptied first and filled a moment later, so the same text
 * twice in a row is read twice; a newer message replaces one not yet placed. The region is emptied
 * again {@link CLEAR_DELAY_MS} after its message was placed; a newer message cancels that (one
 * timer per region), so an older timer never empties a newer message.
 */
export function announce(message: string, politeness: Politeness = 'polite'): void {
  mountAnnouncer();
  if (regions === undefined) return;
  const region = regions[politeness];
  clearTimeout(region.timer);
  region.element.textContent = '';
  region.timer = setTimeout(() => {
    region.element.textContent = message;
    region.timer = setTimeout(() => {
      region.element.textContent = '';
      region.timer = undefined;
    }, CLEAR_DELAY_MS);
  }, PLACE_DELAY_MS);
}
