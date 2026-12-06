// The file interface (M4, docs/m4-plan.md T9–T12). The first load holds only what this module
// exports: the attach button, the drop zone, the paste hand-off, the boxes a message's files take,
// and the lazy parts' handles. The uploads (`runtime/`), the tiles (`view/`) and the picture viewer
// (`viewer/`) are lazy chunks with their own size budgets (`scripts/measure-size.mjs`).
export { AttachButton, FileDropZone, filesTrayPart, pasteFiles } from './Attach.tsx';
export { sendFiles, useFilesWanted } from './hand.ts';
export type { FileTarget } from './hand.ts';
