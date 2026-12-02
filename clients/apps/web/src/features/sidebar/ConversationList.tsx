import { useParams } from '@tanstack/react-router';
import { forwardRef, useRef, useState } from 'react';
import { Virtuoso } from 'react-virtuoso';
import type {
  ItemProps as VirtuosoItemProps,
  ListProps as VirtuosoListProps,
  VirtuosoHandle,
} from 'react-virtuoso';
import { useConversationIds } from '../../data/index.ts';
import { useListNavigation } from '../../ui/index.ts';
import type { ListNavigation, ListProps } from '../../ui/index.ts';
import { ConversationRow } from './ConversationRow.tsx';

interface ListContext {
  readonly label: string;
  readonly listProps: ListProps;
  /** The list's length: each row says its place in it (only the rows in view are drawn). */
  readonly count: number;
}

// Virtuoso's list element with the kit's list props (one tab stop, focus handed to the active
// row); the arrow keys are handled on the rows' links, where the focus is. Module-level
// components: Virtuoso remounts the list when they change identity.
const ListElement = forwardRef<
  HTMLDivElement,
  VirtuosoListProps & { readonly context?: ListContext }
>(function ListElement({ context, children, ...props }, ref) {
  const listProps = context?.listProps;
  return (
    <div
      {...props}
      role="list"
      aria-label={context?.label}
      onFocus={listProps?.onFocus}
      ref={(element) => {
        // Virtuoso's own ref and the kit's; React 19 runs the returned cleanup.
        if (typeof ref === 'function') ref(element);
        else if (ref !== null) ref.current = element;
        const cleanup = listProps?.ref(element);
        return () => {
          cleanup?.();
          if (typeof ref === 'function') ref(null);
          else if (ref !== null) ref.current = null;
        };
      }}
      className="flex flex-col gap-0.5 px-1.5 pb-2"
    >
      {children}
    </div>
  );
});

// A row's place and the list's total ("3 of 40" to a screen reader, K05): the list draws only the
// rows in view, so the tree alone would not show that more exist.
function ItemElement({
  context,
  item: _item,
  ...props
}: VirtuosoItemProps<unknown> & { readonly context?: ListContext }) {
  return (
    <div
      {...props}
      role="listitem"
      aria-posinset={props['data-index'] + 1}
      {...(context === undefined ? {} : { 'aria-setsize': context.count })}
    />
  );
}

const components = { List: ListElement, Item: ItemElement };

/**
 * The conversations, newest activity first, in the store's order (`useConversationIds`): nothing
 * is sorted or filtered here; each row says its place in the whole. Virtualized, so five hundred conversations cost as much as the rows
 * on screen. The keyboard moves through it with the kit's list navigation (arrows, Home, End,
 * Page Up and Down); Enter opens the conversation.
 */
export function ConversationList({ label }: { readonly label: string }) {
  const ids = useConversationIds();
  const { conversationId: current } = useParams({ strict: false });
  const virtuoso = useRef<VirtuosoHandle>(null);
  const [chosen, setChosen] = useState<string | null>(null);
  // The active row follows the conversation it was set on, so a reorder does not move the focus
  // to another conversation; it starts on the open conversation.
  const activeId = chosen ?? current ?? ids.at(0) ?? null;
  const found = activeId === null ? -1 : ids.indexOf(activeId);
  const activeIndex = found < 0 ? 0 : found;

  const navigation: ListNavigation = useListNavigation({
    count: ids.length,
    activeIndex,
    onActiveIndexChange: (index) => {
      setChosen(ids.at(index) ?? null);
    },
    ensureVisible: (index) => {
      virtuoso.current?.scrollIntoView({ index });
    },
  });

  const context: ListContext = {
    label,
    listProps: navigation.getListProps(),
    count: ids.length,
  };

  return (
    <Virtuoso
      ref={virtuoso}
      className="min-h-0 flex-1"
      // A first guess at a row's height (a little under the real one): without it Virtuoso draws
      // one probe row first and the rest a frame later, and their names went out in two requests.
      defaultItemHeight={56}
      totalCount={ids.length}
      computeItemKey={(index) => ids.at(index) ?? index}
      context={context}
      components={components}
      itemContent={(index) => {
        const id = ids.at(index);
        return id === undefined ? null : (
          <ConversationRow
            id={id}
            active={index === activeIndex}
            itemProps={navigation.getItemProps(index)}
            onKeyDown={navigation.onKeyDown}
          />
        );
      }}
    />
  );
}
