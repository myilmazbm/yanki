// The reactions' lazy parts (out of the first load): the picker of the standard set with its
// data, and who reacted. Each is drawn inside a `PartBoundary`; the shell fetches them on idle
// once a conversation is open (`shell/conversationParts.ts`).
import { lazyPart } from '../../shell/lazyPart.ts';

/** The standard set's picker: loaded when first opened, or on idle. */
export const emojiPickerPart = lazyPart('EmojiPicker', () =>
  import('./EmojiPicker.tsx').then((module) => module.default),
);

/** The dialog and its paged read: loaded when first opened, or on idle. */
export const reactionDetailDialogPart = lazyPart('ReactionDetailDialog', () =>
  import('./ReactionDetailDialog.tsx').then((module) => module.default),
);

/** Fetches the reactions' parts (the idle preload): `true` once both are loaded; never rejects. */
export async function preloadReactionParts(): Promise<boolean> {
  return (await emojiPickerPart.preload()) && reactionDetailDialogPart.preload();
}
