import { isYankiApiError } from '@yanki/core';
import type { ConversationSettings, NotifyLevel } from '@yanki/core';
import { MoreHorizontal, Users } from 'lucide-react';
import { useChatClient, useM3Gate } from '../../data/index.ts';
import { useGroupDetails } from '../../shell/groupDetails.tsx';
import {
  announce,
  IconButton,
  Menu,
  MenuCheckboxItem,
  MenuItem,
  MenuRadioGroup,
  MenuRadioItem,
  MenuSeparator,
  useT,
} from '../../ui/index.ts';
import { sidebarMessages } from './messages.ts';

const levels: readonly NotifyLevel[] = ['all', 'mentions', 'none'];

function isNotifyLevel(value: string): value is NotifyLevel {
  return (levels as readonly string[]).includes(value);
}

/**
 * The row's menu: a group's details (P20 (ge), the M2 member routes: at any feature level), then
 * mute and notification level (T6), the member's own settings on the server.
 * The change is not drawn ahead of the server: the client applies the returned row before its
 * call resolves, so the row, the counters and the tab follow at once from the hooks. Below
 * feature level 3 the server has no such settings: the menu says so instead of failing.
 */
export function ConversationMenu({
  conversationId,
  name,
  group = false,
  muted,
  notifyLevel,
  tabIndex,
}: {
  readonly conversationId: string;
  readonly name: string;
  /** A group conversation: its details are offered. */
  readonly group?: boolean;
  readonly muted: boolean;
  readonly notifyLevel: NotifyLevel;
  /** The list is one tab stop: only the active row's button is in the tab order. */
  readonly tabIndex: number;
}) {
  const t = useT(sidebarMessages);
  const client = useChatClient();
  const gate = useM3Gate();
  const available = gate === 'open';
  const openDetails = useGroupDetails();

  function update(settings: ConversationSettings) {
    client.updateConversationSettings(conversationId, settings).catch((error: unknown) => {
      const rateLimited = isYankiApiError(error) && error.status === 429;
      announce(t(rateLimited ? 'settingsRateLimited' : 'settingsFailed'), 'assertive');
    });
  }

  return (
    <Menu
      align="end"
      trigger={
        <IconButton
          label={t('options', { name })}
          icon={<MoreHorizontal aria-hidden />}
          size="sm"
          tabIndex={tabIndex}
          className="opacity-0 group-focus-within:opacity-100 group-hover:opacity-100 focus-visible:opacity-100 aria-expanded:opacity-100"
        />
      }
    >
      {group && openDetails !== null ? (
        <>
          <MenuItem
            icon={<Users aria-hidden />}
            onSelect={() => {
              openDetails(conversationId);
            }}
          >
            {t('groupDetails')}
          </MenuItem>
          <MenuSeparator />
        </>
      ) : null}
      {available ? (
        <>
          <MenuCheckboxItem
            checked={muted}
            onCheckedChange={(checked) => {
              update({ muted: checked });
            }}
          >
            {t('mute')}
          </MenuCheckboxItem>
          <MenuSeparator />
          <MenuRadioGroup
            value={notifyLevel}
            onValueChange={(value) => {
              if (isNotifyLevel(value) && value !== notifyLevel) update({ notifyLevel: value });
            }}
          >
            <MenuRadioItem value="all">{t('notifyAll')}</MenuRadioItem>
            <MenuRadioItem value="mentions">{t('notifyMentions')}</MenuRadioItem>
            <MenuRadioItem value="none">{t('notifyNone')}</MenuRadioItem>
          </MenuRadioGroup>
        </>
      ) : gate === 'closed' ? (
        <MenuItem disabled onSelect={() => undefined}>
          {t('settingsUnavailable')}
        </MenuItem>
      ) : (
        // No level known yet (a first load on this device): the settings come in a moment.
        <MenuItem disabled onSelect={() => undefined}>
          {t('settingsLoading')}
        </MenuItem>
      )}
    </Menu>
  );
}
