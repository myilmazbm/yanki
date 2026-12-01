// Reactions (K8, T3): the summary under a message and who reacted. The shell hands them to the
// timeline's rows (`MessageSlots`). The "add a reaction" control (`ReactButton.tsx`) loads with a
// row's actions, the picker and the detail dialog when first opened: not exported here, so they
// stay out of the first load.
export { ReactionBar } from './ReactionBar.tsx';
export { ReactionDetail } from './ReactionDetail.tsx';
