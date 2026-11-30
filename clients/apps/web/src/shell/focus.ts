/**
 * Focus across a switch to the shell. When a screen that holds the focus is replaced by the shell
 * ("Use here" on the other-tab screen, a completed sign-in), the focused element disappears and
 * the browser drops focus to the document. Such a screen asks for the hand-over just before it
 * switches; the shell, once mounted, moves the focus to its main pane, so keyboard and screen
 * reader users continue where the content starts. A first page load asks nothing and the focus
 * stays where the browser puts it (the skip link comes first then).
 */
let requested = false;

export function requestShellFocus(): void {
  requested = true;
}

/** The shell's side: true once per request. */
export function takeShellFocusRequest(): boolean {
  const was = requested;
  requested = false;
  return was;
}
