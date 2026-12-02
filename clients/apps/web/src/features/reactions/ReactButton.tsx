import type { MessageView } from '@yanki/core';
import { SmilePlus } from 'lucide-react';
import { Popover } from 'radix-ui';
import { Suspense, useState } from 'react';
import { useChatClient, useFailureLog, useOutdated } from '../../data/index.ts';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { announce, IconButton, Spinner, useT } from '../../ui/index.ts';
import { reactionMessages } from './messages.ts';
import { emojiPickerPart } from './parts.ts';
import { reactionPickerMessages } from './picker/messages.ts';
import { toggleReaction } from './toggle.ts';

/**
 * The standard set's picker loads when first opened, or on idle (out of the first load); when it
 * cannot be loaded the popover holds the boundary's note instead.
 */
const EmojiPicker = emojiPickerPart.Component;

/**
 * "Add a reaction" among a message's actions: opens the picker of the standard set (K8: no custom
 * emoji) in a popover; a pick adds the user's reaction (or removes it when it is theirs already)
 * and closes it. Escape closes it and returns the focus to this button.
 */
export function ReactButton({
  view,
  tabIndex,
  onOpenChange,
}: {
  readonly conversationId: string;
  readonly view: MessageView;
  readonly tabIndex: number;
  readonly onOpenChange: (open: boolean) => void;
}) {
  const t = useT(reactionPickerMessages);
  const tRow = useT(reactionMessages);
  const client = useChatClient();
  const failures = useFailureLog();
  const outdated = useOutdated();
  const [open, setOpen] = useState(false);
  const change = (next: boolean): void => {
    setOpen(next);
    onOpenChange(next);
  };
  return (
    <Popover.Root open={open} onOpenChange={change}>
      <Popover.Trigger asChild>
        <IconButton
          label={t('addReaction')}
          icon={<SmilePlus aria-hidden />}
          size="sm"
          tabIndex={tabIndex}
        />
      </Popover.Trigger>
      <Popover.Portal>
        <Popover.Content
          side="top"
          align="end"
          sideOffset={6}
          collisionPadding={8}
          aria-label={t('pickerLabel')}
          className="z-(--yk-z-popover) rounded-md border border-line bg-raised p-2 text-fg shadow-popover data-[state=open]:animate-fade-in"
        >
          <PartBoundary className="max-w-64 p-2">
            <Suspense fallback={<Spinner size="sm" label={t('pickerLoading')} className="m-4" />}>
              <EmojiPicker
                onPick={(emoji) => {
                  change(false);
                  toggleReaction(client, failures, view, emoji).catch(() => {
                    announce(tRow(outdated ? 'notQueuedOutdated' : 'notQueued'), 'assertive');
                  });
                }}
              />
            </Suspense>
          </PartBoundary>
        </Popover.Content>
      </Popover.Portal>
    </Popover.Root>
  );
}
