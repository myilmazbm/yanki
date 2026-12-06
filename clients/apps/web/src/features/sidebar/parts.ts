// The Chat list's lazy part (out of the first load): the dialog of "Go to a chat", drawn inside a
// `PartBoundary` by its shortcut gate (`JumpShortcut.tsx`), which fetches it in its first idle
// period; the conversation's idle run (`shell/conversationParts.ts`) tries again after a failure.
import { lazyPart } from '../../shell/lazyPart.ts';

/** "Go to a chat": loaded on the gate's first idle period, or when first opened. */
export const jumpDialogPart = lazyPart('JumpDialog', () =>
  import('./JumpDialog.tsx').then((module) => module.JumpDialog),
);
