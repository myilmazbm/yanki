// The timeline's lazy parts (out of the first load): a row's actions and its delete dialog, and
// a refused change's note with its announcing half. Each is drawn inside a `PartBoundary`, and the
// shell fetches them on idle once a conversation is open (`shell/conversationParts.ts`).
import { lazyPart } from '../../shell/lazyPart.ts';

/** A message's actions: loaded when a row is first hovered or focused, or on idle. */
export const messageActionsPart = lazyPart('MessageActions', () =>
  import('./MessageActions.tsx').then((module) => module.MessageActions),
);

/** The place of a message's editor in its row: loaded when a row is first edited, or on idle. */
export const editorPlacePart = lazyPart('EditorPlace', () =>
  import('./EditorPlace.tsx').then((module) => module.EditorPlace),
);

export const deleteDialogPart = lazyPart('DeleteDialog', () =>
  import('./DeleteDialog.tsx').then((module) => module.DeleteDialog),
);

/**
 * A refused change's note loads, with the actions' texts, when a row first has one (it appears
 * after the refusal arrives in any case, so loading it then adds no shift of its own), or on idle.
 */
export const failureNotePart = lazyPart('FailureNote', () =>
  import('./FailureNote.tsx').then((module) => module.FailureNote),
);

/** The announcing half and the texts load at the first refusal, or on idle. */
export const failureAnnouncementsPart = lazyPart('FailureAnnouncements', () =>
  import('./FailureNote.tsx').then((module) => module.FailureAnnouncements),
);

/** Fetches the timeline's parts (the idle preload): `true` once all are loaded; never rejects. */
export async function preloadTimelineParts(): Promise<boolean> {
  for (const part of [
    messageActionsPart,
    editorPlacePart,
    deleteDialogPart,
    failureNotePart,
    failureAnnouncementsPart,
  ])
    if (!(await part.preload())) return false;
  return true;
}
