/**
 * The search shortcut's request to focus the search field, kept outside React so it survives the
 * lazy load of the search screen: the shortcut sets it and navigates; the field takes it when it
 * mounts, or at once when it is already on screen.
 */
let requested = false;
const listeners = new Set<() => void>();

export function requestSearchFocus(): void {
  requested = true;
  for (const listener of listeners) listener();
}

/** `true` once per request. */
export function takeSearchFocus(): boolean {
  const was = requested;
  requested = false;
  return was;
}

export function onSearchFocusRequest(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

/** The shortcut, for `aria-keyshortcuts` and the help text. */
export const SEARCH_SHORTCUTS = 'Control+E Control+Shift+F';

/**
 * Ctrl+E (Cmd+E on a Mac) outside text fields, where editors bind it (inline code), and
 * Ctrl+Shift+F everywhere, the writing field included.
 */
export function isSearchShortcut(event: KeyboardEvent): boolean {
  if (!(event.ctrlKey || event.metaKey) || event.altKey || event.defaultPrevented) return false;
  if (event.shiftKey) return event.key === 'f' || event.key === 'F';
  return (event.key === 'e' || event.key === 'E') && !isEditable(event.target);
}

function isEditable(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false;
  if (target.isContentEditable) return true;
  if (target instanceof HTMLTextAreaElement || target instanceof HTMLSelectElement) return true;
  if (!(target instanceof HTMLInputElement)) return false;
  return !['button', 'checkbox', 'radio', 'submit', 'reset', 'range', 'color', 'file'].includes(
    target.type,
  );
}
