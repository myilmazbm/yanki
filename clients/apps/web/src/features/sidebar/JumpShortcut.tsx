import { useOptionalChatClient } from '@yanki/hooks';
import { useEffect, useState } from 'react';
import type { ReactNode } from 'react';
import { JumpDialog } from './JumpDialog.tsx';

const requests = new Set<() => void>();

/** Opens "Go to a chat" (the Chat list's button; the shortcut opens it itself). */
export function requestJump(): void {
  for (const listener of requests) listener();
}

/**
 * The shell, and around it "Go to a chat" with its shortcut (P20 (gm)): Ctrl+K (Cmd+K on a Mac)
 * opens it in every section of the app, as the search shortcut opens search. The key is left alone
 * while typing (a text field, the writing field among them, may bind it) and while a dialog, a
 * menu or a list box holds the focus (the key belongs to what is open there).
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
      if (event.key !== 'k' && event.key !== 'K') return;
      if (!(event.ctrlKey || event.metaKey) || event.altKey || event.shiftKey) return;
      if (event.defaultPrevented || keepsKey(event.target)) return;
      event.preventDefault();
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

/** Whether the focused element keeps the key: a text field, or something inside an open layer. */
function keepsKey(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false;
  if (target.closest('[role="dialog"],[role="alertdialog"],[role="menu"],[role="listbox"]'))
    return true;
  if (target.isContentEditable) return true;
  if (target instanceof HTMLTextAreaElement || target instanceof HTMLSelectElement) return true;
  if (!(target instanceof HTMLInputElement)) return false;
  return !['button', 'checkbox', 'radio', 'submit', 'reset', 'range', 'color', 'file'].includes(
    target.type,
  );
}
