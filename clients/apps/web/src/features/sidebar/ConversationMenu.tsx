import { FEATURE_LEVEL_M3, isYankiApiError } from '@yanki/core';
import type { ConversationSettings, NotifyLevel } from '@yanki/core';
import { MoreHorizontal } from 'lucide-react';
import { useChatClient, useFeatureLevel } from '../../data/index.ts';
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
 * The row's menu: mute and notification level (T6), the member's own settings on the server.
 * The change is not drawn ahead of the server: the client applies the returned row before its
 * call resolves, so the row, the counters and the tab follow at once from the hooks. Below
 * feature level 3 the server has no such settings: the menu says so instead of failing.
 */
export function ConversationMenu({
  conversationId,
  name,
  muted,
  notifyLevel,
  tabIndex,
}: {
  readonly conversationId: string;
  readonly name: string;
  readonly muted: boolean;
  readonly notifyLevel: NotifyLevel;
  /** The list is one tab stop: only the active row's button is in the tab order. */
  readonly tabIndex: number;
}) {
  const t = useT(sidebarMessages);
  const client = useChatClient();
  const available = useFeatureLevel() >= FEATURE_LEVEL_M3;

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
      ) : (
        <MenuItem disabled onSelect={() => undefined}>
          {t('settingsUnavailable')}
        </MenuItem>
      )}
    </Menu>
  );
}
