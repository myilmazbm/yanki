import type { MessageView, MyReactionState } from '@yanki/core';

/** "My reaction" to one emoji of a message as a chip shows it. */
export interface ShownReaction {
  /** `unknown`: no source said (docs/protocol.md "Benim tepkim"); shown as not reacted. */
  readonly mine: MyReactionState;
  /** An own add or remove of this emoji is queued or awaits its state (the pending layer). */
  readonly pending: boolean;
}

/**
 * "My reaction" with the pending layer applied. `MessageView.myReactions` is the engine's fact
 * without the layer; the layer is seen in `displayReactions` against the stored summary: an own
 * add raises the emoji's count by one, an own remove lowers it (an add and a remove of the same
 * emoji cancel out, and then the fact stands). A queued change wins over the fact while it waits:
 * the chip follows what the user did, and returns to the server's state if the change is refused.
 */
export function shownReaction(view: MessageView, emoji: string): ShownReaction {
  const fact = view.myReactions.get(emoji) ?? 'unknown';
  if (!view.pending.includes('addReaction') && !view.pending.includes('removeReaction'))
    return { mine: fact, pending: false };
  const shown = view.displayReactions.find((group) => group.emoji === emoji)?.count ?? 0;
  const stored = view.stored?.reactions?.find((group) => group.emoji === emoji)?.count ?? 0;
  if (shown > stored) return { mine: 'yes', pending: true };
  if (shown < stored) return { mine: 'no', pending: true };
  return { mine: fact, pending: false };
}
