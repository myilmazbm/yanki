import { FEATURE_LEVEL_M3 } from '@yanki/core';
import type { MessageMentions } from '@yanki/core';
import { useId, useLayoutEffect, useRef, useState } from 'react';
import type {
  ChangeEvent,
  CompositionEvent,
  KeyboardEvent,
  RefObject,
  SyntheticEvent,
} from 'react';
import { useDirectoryCache, useFeatureLevel } from '../../data/index.ts';
import { useT } from '../../ui/index.ts';
import { textMessages } from '../../text/messages.ts';
import { composerMessages } from './messages.ts';
import {
  dropPickSpace,
  fromDraft,
  fromWire,
  insertMention,
  mentionQuery,
  putBack,
  toDraft,
  toWire,
  uniqueLabel,
} from './mentionText.ts';
import type { FieldText, MentionQuery, PickedMention } from './mentionText.ts';

/** What the (lazy) mention picker gives the field to drive it from the keyboard. */
export interface PickerHandle {
  /** Suggestions shown now. */
  readonly count: number;
  move(delta: number): void;
  /** Picks the active suggestion; `false` when there is none. */
  pick(): boolean;
}

/** A suggestion chosen in the picker. */
export interface MentionChoice {
  /** A canonical user id, or `everyone`. */
  readonly id: string;
  /** The name the field shows after `@`. */
  readonly name: string;
}

/** What the field hands the picker while an `@name` is typed. */
export interface PickerProps {
  readonly conversationId: string;
  readonly query: string;
  readonly listId: string;
  readonly handleRef: RefObject<PickerHandle | null>;
  readonly onPick: (choice: MentionChoice) => void;
  readonly onActiveChange: (optionId: string | undefined) => void;
}

export interface MentionField {
  readonly text: string;
  readonly picked: readonly PickedMention[];
  readonly setText: (text: string) => void;
  /**
   * A send that could not be queued gives its text (and picked people) back without overwriting
   * what was typed since ({@link putBack}); the caret stays where the user is typing.
   */
  readonly putBack: (failed: FieldText) => void;
  /** The textarea's handlers and the combobox attributes while the picker is open. */
  readonly fieldProps: {
    readonly value: string;
    readonly onChange: (event: ChangeEvent<HTMLTextAreaElement>) => void;
    readonly onSelect: (event: SyntheticEvent<HTMLTextAreaElement>) => void;
    readonly onCompositionStart: (event: CompositionEvent<HTMLTextAreaElement>) => void;
    readonly onCompositionEnd: (event: CompositionEvent<HTMLTextAreaElement>) => void;
    readonly 'aria-autocomplete': 'list';
    readonly 'aria-expanded': boolean;
    readonly 'aria-controls'?: string;
    readonly 'aria-activedescendant'?: string;
  };
  /** Keys of the picker (arrows, Enter, Tab, Escape); `true` when the key was the picker's. */
  readonly onPickerKey: (event: KeyboardEvent<HTMLTextAreaElement>) => boolean;
  /** Present while an `@name` is typed (feature level 3): render the picker with these. */
  readonly picker: PickerProps | undefined;
  /** The body and typed list of what the field holds now. */
  readonly wire: () => { readonly body: string; readonly mentions: MessageMentions };
  /** What the field holds now as a draft ({@link toDraft}). */
  readonly draft: () => string;
}

/**
 * A writing field with mentions (K6, T4): typing `@` offers people of the conversation (and,
 * where the writer may use it, everyone) in a picker that loads when first used; the arrow keys
 * move in it, Enter or Tab picks, Escape closes it. A pick puts `@Name` in the field; what is sent
 * is the body with tokens and the typed list ({@link toWire}). Below feature level 3 nothing is
 * offered (a mention would wait in the queue until the server announces level 3).
 *
 * `initial` is a draft ({@link toDraft}: the field's own text with its picked people), or the
 * message being edited: its body in the wire form with its typed list.
 */
export function useMentionField(
  conversationId: string,
  field: RefObject<HTMLTextAreaElement | null>,
  initial:
    { readonly draft: string } | { readonly body: string; readonly mentions: MessageMentions },
): MentionField {
  const t = useT(composerMessages);
  const words = useT(textMessages);
  const directory = useDirectoryCache();
  const enabled = useFeatureLevel() >= FEATURE_LEVEL_M3;
  const listId = useId();
  /**
   * `space`: the index of the space the last pick added, while the field still holds what the pick
   * left and the caret has not moved (P20 fl); any input or caret move forgets it.
   */
  const [state, setState] = useState<{
    text: string;
    picked: readonly PickedMention[];
    caret: number;
    space?: number;
  }>(() => {
    const read =
      'draft' in initial
        ? fromDraft(initial.draft)
        : fromWire(initial.body, initial.mentions, (id) =>
            id === 'everyone'
              ? words('everyone')
              : `@${directory.get(id)?.displayName ?? t('someone')}`,
          );
    return { text: read.text, picked: read.picked, caret: read.text.length };
  });
  const [dismissed, setDismissed] = useState<number>();
  const [activeId, setActiveId] = useState<string>();
  const handleRef = useRef<PickerHandle | null>(null);
  // The caret a pick puts after the inserted name. It is set in the same commit that writes the
  // pick's text, before the browser handles another key: a later step (a timer) would move the
  // caret back over what the user typed in between.
  const pendingCaret = useRef<number | undefined>(undefined);
  // What a pick left (its text and the index of its space) when a composition began right after
  // it: a dead-key apostrophe (US-International and similar layouts) arrives as a composition,
  // and the committed composition is judged like a typed key when it ends (P20 fl).
  const compositionBase = useRef<{ text: string; space: number } | undefined>(undefined);

  useLayoutEffect(() => {
    const caret = pendingCaret.current;
    const element = field.current;
    if (caret === undefined || element === null) return;
    pendingCaret.current = undefined;
    element.focus();
    element.setSelectionRange(caret, caret);
  }, [state, field]);

  const query: MentionQuery | undefined = enabled
    ? mentionQuery(state.text, state.caret)
    : undefined;
  const open = query !== undefined && query.start !== dismissed;

  const setText = (text: string): void => {
    setState((previous) => ({ text, picked: previous.picked, caret: text.length }));
  };

  const giveBack = (failed: FieldText): void => {
    setState((previous) => {
      const next = putBack(failed, previous);
      if (next.offset === 0)
        return { text: next.text, picked: next.picked, caret: next.text.length };
      const caret = previous.caret + next.offset;
      // The field keeps the focus and the caret it had; nothing takes the focus from elsewhere.
      if (field.current !== null && field.current === document.activeElement)
        pendingCaret.current = caret;
      return { text: next.text, picked: next.picked, caret };
    });
  };

  const onChange = (event: ChangeEvent<HTMLTextAreaElement>): void => {
    const { value, selectionStart } = event.target;
    const native = event.nativeEvent as Partial<InputEvent>;
    // Only a key typed (not a paste or a drop) takes the place of a pick's space; a composition
    // is judged when it ends (onCompositionEnd).
    const typed =
      native.isComposing !== true &&
      (native.inputType === undefined || native.inputType === 'insertText');
    setState((previous) => {
      const dropped =
        typed && previous.space !== undefined
          ? dropPickSpace(previous.text, previous.space, value, selectionStart)
          : undefined;
      if (dropped === undefined)
        return { text: value, picked: previous.picked, caret: selectionStart };
      // The value differs from what the browser shows: the caret goes after the character.
      pendingCaret.current = dropped.caret;
      return { text: dropped.text, picked: previous.picked, caret: dropped.caret };
    });
  };

  const onCompositionStart = (): void => {
    compositionBase.current =
      state.space !== undefined && state.caret === state.space + 1
        ? { text: state.text, space: state.space }
        : undefined;
  };

  const onCompositionEnd = (event: CompositionEvent<HTMLTextAreaElement>): void => {
    const base = compositionBase.current;
    compositionBase.current = undefined;
    if (base === undefined) return;
    const { value, selectionStart } = event.currentTarget;
    const dropped = dropPickSpace(base.text, base.space, value, selectionStart);
    if (dropped === undefined) return;
    pendingCaret.current = dropped.caret;
    setState((previous) => ({ text: dropped.text, picked: previous.picked, caret: dropped.caret }));
  };

  const onSelect = (event: SyntheticEvent<HTMLTextAreaElement>): void => {
    const caret = event.currentTarget.selectionStart;
    setState((previous) =>
      previous.caret === caret ? previous : { text: previous.text, picked: previous.picked, caret },
    );
  };

  const onPick = (choice: MentionChoice): void => {
    if (query === undefined) return;
    const existing = state.picked.find((mention) => mention.id === choice.id);
    const wanted = choice.id === 'everyone' ? choice.name : `@${choice.name}`;
    const label = existing?.label ?? uniqueLabel(wanted, choice.id, state.picked);
    const next = insertMention(state.text, query, state.caret, label);
    setState({
      text: next.text,
      caret: next.caret,
      picked: existing === undefined ? [...state.picked, { id: choice.id, label }] : state.picked,
      space: next.caret - 1,
    });
    setActiveId(undefined);
    pendingCaret.current = next.caret;
  };

  const onPickerKey = (event: KeyboardEvent<HTMLTextAreaElement>): boolean => {
    if (!open || event.nativeEvent.isComposing) return false;
    const handle = handleRef.current;
    switch (event.key) {
      case 'ArrowDown':
      case 'ArrowUp':
        if (handle === null || handle.count === 0) return false;
        event.preventDefault();
        handle.move(event.key === 'ArrowDown' ? 1 : -1);
        return true;
      case 'Enter':
      case 'Tab':
        if (event.shiftKey || handle?.pick() !== true) return false;
        event.preventDefault();
        return true;
      case 'Escape':
        event.preventDefault();
        event.stopPropagation();
        setDismissed(query.start);
        setActiveId(undefined);
        return true;
      default:
        return false;
    }
  };

  const picker: PickerProps | undefined = open
    ? {
        conversationId,
        query: query.query,
        listId,
        handleRef,
        onPick,
        onActiveChange: setActiveId,
      }
    : undefined;

  return {
    text: state.text,
    picked: state.picked,
    setText,
    putBack: giveBack,
    fieldProps: {
      value: state.text,
      onChange,
      onSelect,
      onCompositionStart,
      onCompositionEnd,
      'aria-autocomplete': 'list',
      'aria-expanded': open,
      ...(open ? { 'aria-controls': listId } : {}),
      ...(open && activeId !== undefined ? { 'aria-activedescendant': activeId } : {}),
    },
    onPickerKey,
    picker,
    wire: () => toWire(state.text, state.picked),
    draft: () => toDraft(state.text, state.picked),
  };
}
