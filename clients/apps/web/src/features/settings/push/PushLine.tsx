// The settings line of web push (M5, T15 d): whether this browser is notified while Yankı is closed.
import { useT } from '../../../ui/index.ts';
import { settingsPageMessages } from '../page/messages.ts';
import { usePushStatus } from './usePush.ts';
import type { PushStatus } from './webPush.ts';

const TEXT = {
  on: 'pushOn',
  pending: 'pushPending',
  off: 'pushOff',
  permission: 'pushPermission',
  'not-offered': 'pushNotOffered',
  unsupported: 'pushUnsupported',
  desktop: 'pushDesktop',
  refused: 'pushRefused',
  failed: 'pushFailed',
} as const satisfies Record<Exclude<PushStatus, 'unknown'>, string>;

/** One line under the notification settings; nothing while the state is not known yet. */
export function PushLine() {
  const t = useT(settingsPageMessages);
  const status = usePushStatus();
  if (status === 'unknown') return null;
  return (
    <p className="text-sm text-fg-muted" data-push-status={status}>
      <span className="font-medium text-fg">{t('pushTitle')}</span> {t(TEXT[status])}
    </p>
  );
}
