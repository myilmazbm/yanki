/**
 * Where focus goes back to when a dialog opened from a menu item closes. The item is gone by
 * then (the menu closed when it was selected), so `Menu` records its button here when it opens
 * and `Dialog` falls back to that button. Internal to the kit.
 */
let lastMenuTrigger: HTMLElement | null = null;

export function rememberMenuTrigger(element: HTMLElement | null): void {
  lastMenuTrigger = element;
}

/**
 * The element to return focus to for a dialog opened while `active` had focus: `active` itself,
 * or, when it is an item of a menu, the button of the menu that was opened last.
 */
export function returnTargetFor(active: Element | null): {
  readonly target: HTMLElement | null;
  readonly fallback: HTMLElement | null;
} {
  const target = active instanceof HTMLElement ? active : null;
  const inMenu = target?.closest('[role="menu"]') != null;
  return { target, fallback: inMenu ? lastMenuTrigger : null };
}
