import type { MessageView } from '@yanki/core';
import { createContext } from 'react';
import type { ComponentType } from 'react';

/** What a part of a message row gets: the message as its view shows it. */
export interface RowPartProps {
  readonly conversationId: string;
  readonly view: MessageView;
  /** The row is the list's active one: its controls are in the tab order (`0`), else `-1`. */
  readonly tabIndex: number;
}

/** The reaction summary under a message (the chips). */
export interface ReactionsPartProps extends RowPartProps {
  /** Below feature level 3 the chips are shown, not pressable. */
  readonly enabled: boolean;
  /** The connection is down and the row has something queued (a pending chip waits for it). */
  readonly offline?: boolean;
}

/** The "add a reaction" control of a row's actions. */
export interface ReactButtonProps extends RowPartProps {
  /** The picker opened or closed (the row keeps its actions shown while it is open). */
  readonly onOpenChange: (open: boolean) => void;
}

/** Who reacted with which emoji (the detail read, paged). */
export interface ReactionDetailProps {
  readonly conversationId: string;
  readonly view: MessageView;
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
}

/** A root's thread summary under it. */
export interface ThreadSummaryProps extends RowPartProps {
  readonly onOpen: () => void;
}

/** "Call back" on a call card (M5): the calls draw it (`shell/ConversationScreen.tsx`). */
export interface CallBackProps {
  readonly conversationId: string;
  readonly tabIndex: number;
}

/** Editing one's own message in place. */
export interface EditorProps {
  readonly conversationId: string;
  readonly view: MessageView;
  /** Saved (queued) or cancelled: the row shows the message again. */
  readonly onDone: () => void;
  /** The text to open with: a half-written edit that came back with its conversation. */
  readonly draft?: string | undefined;
  /** Told what the field holds as a draft; `''` while nothing is changed. */
  readonly onDraft?: ((draft: string) => void) | undefined;
}

/**
 * The parts other features draw inside a message row (features do not import each other; the
 * shell fills this, `shell/ConversationScreen.tsx`). A part left out is not drawn. The value must
 * keep its identity (every row reads it): the shell builds it once per conversation screen.
 */
export interface MessageSlots {
  readonly Reactions?: ComponentType<ReactionsPartProps>;
  readonly ReactButton?: ComponentType<ReactButtonProps>;
  readonly ReactionDetail?: ComponentType<ReactionDetailProps>;
  readonly ThreadSummary?: ComponentType<ThreadSummaryProps>;
  readonly Editor?: ComponentType<EditorProps>;
  readonly CallBack?: ComponentType<CallBackProps>;
  /**
   * Opens the thread of a root in the side pane (the route's `thread`). Absent inside the thread
   * panel: a reply has no thread of its own and the panel's root is the thread already.
   */
  readonly openThread?: (rootId: string) => void;
}

export const MessageSlotsContext = createContext<MessageSlots>({});
