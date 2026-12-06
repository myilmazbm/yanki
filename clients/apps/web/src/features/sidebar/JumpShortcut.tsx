import { useNavigate } from '@tanstack/react-router';
import { useOptionalChatClient } from '@yanki/hooks';
import { Suspense, useCallback, useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { idle } from '../../shell/lazyPart.ts';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { jumpDialogPart } from './parts.ts';

const JumpDialog = jumpDialogPart.Component;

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
 *
 * The dialog is a lazy part (out of the first load): fetched in the gate's first idle period (so
 * it is there before it is asked for, on every section), and drawn once it is first asked for.
 * While a request waits for its code (a cold cache on a slow line), Enter does nothing: the name
 * typed meanwhile stays in the field it went to and is never sent as a message. When the code
 * cannot be loaded, the request is dropped and a note floats where the dialog would have opened;
 * its retry, and the one when the connection is back, load the code without opening the dialog
 * (the next shortcut opens it), and the shortcut pressed while the note shows tries again and
 * opens it.
 */
export function JumpShortcutGate({ children }: { readonly children: ReactNode }) {
  const client = useOptionalChatClient();
  const [open, setOpen] = useState(false);
  // Asked for once: the dialog stays mounted from then on, as it did when it was in the first load.
  const [wanted, setWanted] = useState(false);
  const [failed, setFailed] = useState(false);
  // A new boundary for a shortcut pressed while the note shows (the old one keeps its failure).
  const [attempt, setAttempt] = useState(0);
  const ready = client !== null;
  const navigate = useNavigate();
  const openConversation = useCallback(
    (conversationId: string) => {
      void navigate({ to: '/chat/$conversationId', params: { conversationId } });
    },
    [navigate],
  );
  // The code is loaded / a request waits for it (read in event handlers only).
  const loaded = useRef(false);
  const waiting = useRef(false);
  // The note shows (`failed`, for the shortcut's handler).
  const failedNow = useRef(false);
  useEffect(() => {
    if (!ready) return undefined;
    let live = true;
    void idle()
      .then(() => (live ? jumpDialogPart.preload() : false))
      .then((done) => {
        if (done) loaded.current = true;
      });
    return () => {
      live = false;
    };
  }, [ready]);
  useEffect(() => {
    if (!ready) return undefined;
    const show = (): void => {
      if (!loaded.current) {
        waiting.current = true;
        // Starts a new import after a failure (the render that follows waits for this one).
        void jumpDialogPart.preload().then((done) => {
          loaded.current = done;
          waiting.current = false;
        });
      }
      if (failedNow.current) {
        failedNow.current = false;
        setFailed(false);
        setAttempt((value) => value + 1);
      }
      setWanted(true);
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
    // Before any field's own handler (the writing field sends on Enter).
    function holdEnter(event: KeyboardEvent) {
      if (!waiting.current || event.key !== 'Enter' || event.isComposing) return;
      event.preventDefault();
      event.stopPropagation();
    }
    requests.add(show);
    window.addEventListener('keydown', onKeyDown);
    window.addEventListener('keydown', holdEnter, true);
    return () => {
      requests.delete(show);
      window.removeEventListener('keydown', onKeyDown);
      window.removeEventListener('keydown', holdEnter, true);
    };
  }, [ready]);
  return (
    <>
      {children}
      {ready && (wanted || failed) ? (
        <PartBoundary
          key={attempt}
          className="fixed bottom-6 left-1/2 z-50 -translate-x-1/2 rounded-md border border-line bg-raised px-3 py-2 shadow-popover"
          onFailed={() => {
            // The dialog stays wanted (closed): the note's retry loads its code without opening it.
            setOpen(false);
            failedNow.current = true;
            setFailed(true);
          }}
          onDismiss={() => {
            failedNow.current = false;
            setFailed(false);
            setWanted(false);
          }}
        >
          <Suspense fallback={null}>
            {wanted ? (
              <JumpDialog open={open} onOpenChange={setOpen} openConversation={openConversation} />
            ) : null}
          </Suspense>
        </PartBoundary>
      ) : null}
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
