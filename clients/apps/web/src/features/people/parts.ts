// The people feature's lazy part outside its section (out of the first load): a group's details
// dialog, drawn inside a `PartBoundary` by the shell (`shell/groupDetails.tsx`), which also fetches
// it on idle once a conversation is open (`shell/conversationParts.ts`).
import { lazyPart } from '../../shell/lazyPart.ts';

/** A group conversation's details (P20 (ge)): loaded when first opened, or on idle. */
export const groupDetailsPart = lazyPart('GroupDetailsDialog', () =>
  import('./GroupDetailsDialog.tsx').then((module) => module.GroupDetailsDialog),
);
