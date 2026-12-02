import type { MessageView } from '@yanki/core';
import { memo } from 'react';
import { useChatClient, useFailureLog, useOutdated } from '../../data/index.ts';
import { announce, cx, useFormatters, useT } from '../../ui/index.ts';
import { reactionMessages } from './messages.ts';
import { shownReaction } from './reactionState.ts';
import { toggleReaction } from './toggle.ts';

/**
 * A message's reaction summary (docs/protocol.md "Reaksiyon (T3)"): one chip per emoji with its
 * count, in the summary's order, the pending layer applied (an own change shows at once and is
 * marked as on its way). A chip of the user's own reaction is pressed (`aria-pressed`); where the
 * engine cannot know yet ("unknown") it is drawn as not pressed, and pressing it adds (the server
 * takes a repeated add as a no-op). Pressing a chip adds or removes the user's reaction. Below
 * feature level 3 the chips are shown, not pressable.
 */
export const ReactionBar = memo(function ReactionBar({
  view,
  tabIndex,
  enabled,
  offline = false,
}: {
  readonly conversationId: string;
  readonly view: MessageView;
  readonly tabIndex: number;
  readonly enabled: boolean;
  readonly offline?: boolean;
}) {
  const t = useT(reactionMessages);
  const format = useFormatters();
  const client = useChatClient();
  const failures = useFailureLog();
  const outdated = useOutdated();
  return (
    <div role="group" aria-label={t('summaryLabel')} className="mt-1 flex flex-wrap gap-1">
      {view.displayReactions.map((group) => {
        const shown = shownReaction(view, group.emoji);
        const mine = shown.mine === 'yes';
        const count = format.number(group.count, 'integer');
        const label = [
          t('chipLabel', { emoji: group.emoji, count: group.count }),
          mine ? t('chipMine') : '',
          // A change made offline says that it waits, as the other queued writes do (P20 (gy) 5).
          shown.pending ? t(offline ? 'chipPendingOffline' : 'chipPending') : '',
        ]
          .filter((part) => part !== '')
          .join(', ');
        const chip = cx(
          'inline-flex h-(--yk-size-control-sm) items-center gap-1 rounded-full border px-2 text-sm',
          mine ? 'border-accent bg-selected text-accent-fg' : 'border-line bg-surface text-fg',
          shown.pending ? 'border-dashed opacity-70' : '',
        );
        if (!enabled)
          return (
            <span key={group.emoji} className={chip} aria-label={label} role="img">
              <span aria-hidden>{group.emoji}</span>
              <span aria-hidden>{count}</span>
            </span>
          );
        return (
          <button
            key={group.emoji}
            type="button"
            className={cx(chip, 'enabled:hover:bg-hover')}
            aria-pressed={mine}
            aria-label={label}
            tabIndex={tabIndex}
            onClick={() => {
              toggleReaction(client, failures, view, group.emoji).catch(() => {
                announce(t(outdated ? 'notQueuedOutdated' : 'notQueued'), 'assertive');
              });
            }}
          >
            <span aria-hidden>{group.emoji}</span>
            <span aria-hidden>{count}</span>
          </button>
        );
      })}
    </div>
  );
});
