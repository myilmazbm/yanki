// The composer's lazy part (out of the first load): the mention picker, drawn inside a
// `PartBoundary`; the shell fetches it on idle once a conversation is open
// (`shell/conversationParts.ts`).
import { lazyPart } from '../../shell/lazyPart.ts';

/** The mention picker: loaded when `@` is first typed, or on idle. */
export const mentionPickerPart = lazyPart('MentionPicker', () =>
  import('./MentionPicker.tsx').then((module) => module.default),
);
