import type { MessageView } from '@yanki/core';
import { Suspense, use, useLayoutEffect, useRef } from 'react';
import type { KeyboardEvent, ReactNode, SyntheticEvent } from 'react';
import { createPortal } from 'react-dom';
import { useDrafts } from '../../data/index.ts';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { editDraftKey, keep, keptEdit } from './kept.tsx';
import { MessageSlotsContext } from './slots.ts';

/**
 * The place of an own message's editor in its row. The editor itself is a kept part, drawn into an
 * element of its own that this place takes in: when the row leaves, the field stays as it is (its
 * text, the people picked, the caret) and the row's next place takes it in again. What is typed is
 * also kept with the drafts until the edit ends: it comes back with the conversation.
 */
export function EditorPlace({
  id,
  view,
  body,
  onDone,
}: {
  /** The row's key: the same message in the timeline and in the thread panel is two edits. */
  readonly id: string;
  readonly view: MessageView;
  /** What the row shows while the editor's code loads, or when it cannot be loaded. */
  readonly body: ReactNode;
  readonly onDone: () => void;
}) {
  const { Editor } = use(MessageSlotsContext);
  const place = useRef<HTMLDivElement>(null);
  const { conversationId } = view;
  const drafts = useDrafts();

  // Drawn only once its element is on the page: the editor takes the focus and its height then.
  useLayoutEffect(() => {
    if (Editor === undefined) return;
    const edit = keptEdit(id) ?? { box: document.createElement('div'), done: onDone };
    edit.done = onDone;
    if (edit.box.parentNode !== place.current) place.current?.append(edit.box);
    const draftKey = editDraftKey(conversationId, id);
    const end = (): void => {
      // A save may end after the person left and came back: it ends the field shown now.
      const current = keptEdit(id) ?? edit;
      keep(id, undefined);
      drafts?.set(draftKey, '');
      current.done();
    };
    const onDraft = (draft: string): void => {
      if (keptEdit(id) === edit) drafts?.set(draftKey, draft);
    };
    const draft = drafts?.get(draftKey) ?? '';
    const node = createPortal(
      // Not a control: it hands on what the row around the field would have heard (`handOn`).
      // eslint-disable-next-line jsx-a11y/no-static-element-interactions -- see above
      <div onKeyDown={handOnKey} onDragOver={handOn} onDragLeave={handOn} onDrop={handOn}>
        <PartBoundary className="mt-1" keep={body}>
          <Suspense fallback={body}>
            <Editor
              conversationId={conversationId}
              view={view}
              onDone={end}
              draft={draft === '' ? undefined : draft}
              onDraft={onDraft}
            />
          </Suspense>
        </PartBoundary>
      </div>,
      edit.box,
    );
    keep(id, { conversationId, node, edit });
  }, [id, conversationId, view, body, onDone, Editor, drafts]);

  // The focus goes with the row (to the page's body) and comes back with it, unless the person
  // took it elsewhere meanwhile.
  useLayoutEffect(() => {
    const edit = keptEdit(id);
    if (edit === undefined) return;
    if (document.activeElement === document.body) edit.focused?.focus({ preventScroll: true });
    return () => {
      const active = document.activeElement;
      edit.focused =
        active instanceof HTMLElement && edit.box.contains(active) ? active : undefined;
    };
  }, [id]);

  return <div ref={place} />;
}

/**
 * React hands an event of the editor to the parents of {@link KeptParts}, not to the row the
 * field stands in: files dropped on a reply's editor would go to the conversation instead of its
 * thread. The event ends here and a copy starts from the row's place.
 */
function handOn(event: SyntheticEvent<HTMLElement>): void {
  event.stopPropagation();
  const { nativeEvent } = event;
  const place = event.currentTarget.parentElement?.parentElement;
  const Kind = nativeEvent.constructor as new (type: string, init: Event) => Event;
  if (place?.dispatchEvent(new Kind(nativeEvent.type, nativeEvent)) === false)
    event.preventDefault();
}

/**
 * A key of the editor's buttons (Escape closes the thread panel). The field's own keys are nothing
 * to the row, and are left on their way: the app's shortcuts listen on the document and the window.
 */
function handOnKey(event: KeyboardEvent<HTMLElement>): void {
  if (!event.defaultPrevented && !(event.target instanceof HTMLTextAreaElement)) handOn(event);
}
