// The Chat list's lazy part (out of the first load): the dialog of "Go to a chat", drawn inside a
// `PartBoundary` by its shortcut gate (`JumpShortcut.tsx`); the shell also fetches it on idle once
// a conversation is open (`shell/conversationParts.ts`).
import { lazyPart } from '../../shell/lazyPart.ts';

/** "Go to a chat": loaded when first opened (its shortcut or the list's button), or on idle. */
export const jumpDialogPart = lazyPart('JumpDialog', () =>
  import('./JumpDialog.tsx').then((module) => module.JumpDialog),
);
