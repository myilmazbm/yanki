/**
 * The `seq` search parameter of the conversation route: a positive decimal integer, anything
 * else is no target (a hand-edited URL opens the conversation at its usual place).
 */
export function parseSeq(value: unknown): bigint | undefined {
  const text = typeof value === 'number' ? String(value) : value;
  if (typeof text !== 'string' || !/^(?!0)\d{1,19}$/.test(text)) return undefined;
  return BigInt(text);
}

type JumpAgain = (conversationId: string, seq: bigint) => void;
const jumpAgainListeners = new Set<JumpAgain>();

/**
 * A message link followed to the address already shown (its `seq` is still there while the jump
 * it made lasts): the address does not change, so the open timeline is asked to jump again.
 */
export function requestJumpAgain(conversationId: string, seq: bigint): void {
  for (const listener of jumpAgainListeners) listener(conversationId, seq);
}

/** Hears {@link requestJumpAgain}; returns the unsubscribe. */
export function onJumpAgain(listener: JumpAgain): () => void {
  jumpAgainListeners.add(listener);
  return () => {
    jumpAgainListeners.delete(listener);
  };
}

/**
 * A jump the user asked for (a search result, an Activity item, a message link: every `seq` in the
 * address is one) may take the focus to its target, but never from someone who is typing or
 * working in a dialog, a menu or a picker: then the target is only the list's tab stop.
 */
export function mayTakeFocus(): boolean {
  const active = document.activeElement;
  if (!(active instanceof HTMLElement) || active === document.body) return true;
  if (
    active.isContentEditable ||
    active instanceof HTMLInputElement ||
    active instanceof HTMLTextAreaElement ||
    active instanceof HTMLSelectElement
  )
    return false;
  return (
    active.closest('[role="dialog"],[role="alertdialog"],[role="menu"],[role="listbox"]') === null
  );
}

/**
 * Frames a target row is waited for: the list draws it after measuring, and the virtual list keeps
 * its rows hidden (`visibility: hidden`) until it stands at its first position, where a row cannot
 * take the focus yet.
 */
const FOCUS_FRAMES = 30;

/**
 * Moves the focus to the row `key` inside `container` once it is drawn and shown (a few frames at
 * most), when `focus` is asked and {@link mayTakeFocus} allows it at that moment; with `scroll` the
 * row is first brought to the middle of its scrolling box (a list that is not virtual).
 */
export function focusRowWhenDrawn(
  container: () => HTMLElement | null,
  key: string,
  { focus = true, scroll = false }: { readonly focus?: boolean; readonly scroll?: boolean } = {},
): void {
  let left = FOCUS_FRAMES;
  const attempt = (): void => {
    const row = container()?.querySelector<HTMLElement>(
      `[data-row="${CSS.escape(key)}"] > article`,
    );
    if (row !== null && row !== undefined) {
      if (scroll) row.scrollIntoView({ block: 'center' });
      if (!focus || !mayTakeFocus()) return;
      row.focus({ preventScroll: true });
      // Taken, or the row is still hidden: tried again in the next frame.
      if (document.activeElement === row) return;
    }
    left -= 1;
    if (left > 0) requestAnimationFrame(attempt);
  };
  requestAnimationFrame(attempt);
}
