import { useOptionalChatClient } from '@yanki/hooks';
import { useEffect, useState } from 'react';
import type { ReactNode } from 'react';
import { JumpDialog } from './JumpDialog.tsx';

const requests = new Set<() => void>();

/** Opens "Go to a chat" (the Chat list's button; the shortcut opens it itself). */
export function requestJump(): void {
  for (const listener of requests) listener();
}

/** The shortcuts, for `aria-keyshortcuts` (the hint text says the same in words). */
export const JUMP_SHORTCUTS = 'Control+K Control+G';

/**
 * The shell, and around it "Go to a chat" with its two shortcuts (P20 (gm), (ha) 3), in every
 * section of the app as the search shortcut opens search. Ctrl+K (Cmd+K on a Mac) is left alone
 * while typing (a text field, the writing field among them, may bind it: a later editor's link
 * key). Ctrl+G (Cmd+G) opens it from everywhere, the writing field and the thread's reply field
 * included, and the browser never gets it there (its "find next"). Inside a dialog, a menu or a
 * list box neither key opens it (the key belongs to what is open there); Ctrl+G does nothing
 * there either, the browser's "find next" included, unless what is open handled it first.
 */
export function JumpShortcutGate({ children }: { readonly children: ReactNode }) {
  const client = useOptionalChatClient();
  const [open, setOpen] = useState(false);
  const ready = client !== null;
  useEffect(() => {
    if (!ready) return undefined;
    const show = (): void => {
      setOpen(true);
    };
    function onKeyDown(event: KeyboardEvent) {
      const key = jumpKey(event);
      if (key === null || event.defaultPrevented) return;
      if (key === 'k' && (inLayer(event.target) || isTextField(event.target))) return;
      event.preventDefault();
      if (key === 'g' && inLayer(event.target)) return;
      show();
    }
    requests.add(show);
    window.addEventListener('keydown', onKeyDown);
    return () => {
      requests.delete(show);
      window.removeEventListener('keydown', onKeyDown);
    };
  }, [ready]);
  return (
    <>
      {children}
      {ready ? <JumpDialog open={open} onOpenChange={setOpen} /> : null}
    </>
  );
}

/** Which of the two shortcuts `event` is, if any (no Alt, no Shift). */
function jumpKey(event: KeyboardEvent): 'k' | 'g' | null {
  if (!(event.ctrlKey || event.metaKey) || event.altKey || event.shiftKey) return null;
  if (event.key === 'k' || event.key === 'K') return 'k';
  if (event.key === 'g' || event.key === 'G') return 'g';
  return null;
}

/** Whether the focused element is inside an open layer: a dialog, a menu or a list box. */
function inLayer(target: EventTarget | null): boolean {
  return (
    target instanceof HTMLElement &&
    target.closest('[role="dialog"],[role="alertdialog"],[role="menu"],[role="listbox"]') !== null
  );
}

/** Whether the focused element is a text field (one that may bind Ctrl+K). */
function isTextField(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false;
  if (target.isContentEditable) return true;
  if (target instanceof HTMLTextAreaElement || target instanceof HTMLSelectElement) return true;
  if (!(target instanceof HTMLInputElement)) return false;
  return !['button', 'checkbox', 'radio', 'submit', 'reset', 'range', 'color', 'file'].includes(
    target.type,
  );
}
