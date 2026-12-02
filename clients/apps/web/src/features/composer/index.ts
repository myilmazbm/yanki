// The writing field of a conversation (and of a thread). The shell places it under the timeline
// and in the thread panel. The in-place editor of a message (`MessageEditor.tsx`) is loaded by
// the shell when a row is first edited (`MessageSlots.Editor`): not exported here, so it stays
// out of the first load.
export { Composer } from './Composer.tsx';
/** The idle preload of the mention picker (`shell/conversationParts.ts`). */
export { mentionPickerPart } from './parts.ts';
