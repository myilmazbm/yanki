import { useOptionalChatClient } from '@yanki/hooks';
import { useMemo, useState } from 'react';
import type { ComponentType } from 'react';
import { useServices } from '../platform/services.tsx';
import { SectionLayout } from '../shell/SectionLayout.tsx';
import { shellMessages } from '../shell/messages.ts';
import { cx, Spinner, useT } from '../ui/index.ts';
import { AdminApiContext, createPanelApi } from './api.ts';
import { adminMessages } from './messages.ts';
import { timeZone } from './parts.tsx';
import { IdentitySourcesScreen, SessionsScreen } from './screens/identity.tsx';
import { FilesScreen } from './screens/Files.tsx';
import { LiveCallsScreen, MediaNodesScreen, PushScreen } from './screens/media.tsx';
import { MetricsScreen } from './screens/Metrics.tsx';
import { ModerationScreen } from './screens/Moderation.tsx';
import { AuditLogScreen, ClientErrorsScreen, LossAuditScreen } from './screens/records.tsx';
import { JobsScreen, NodesScreen, SearchIndexScreen } from './screens/system.tsx';

/** The screens of admin panel v1 (K10; files: M4; media and push: M5), in the order of the panel's list. */
const SCREENS = {
  nodes: NodesScreen,
  metrics: MetricsScreen,
  clientErrors: ClientErrorsScreen,
  searchIndex: SearchIndexScreen,
  lossAudit: LossAuditScreen,
  auditLog: AuditLogScreen,
  identitySources: IdentitySourcesScreen,
  jobs: JobsScreen,
  sessions: SessionsScreen,
  moderation: ModerationScreen,
  files: FilesScreen,
  mediaNodes: MediaNodesScreen,
  liveCalls: LiveCallsScreen,
  push: PushScreen,
} satisfies Record<string, ComponentType>;
type ScreenName = keyof typeof SCREENS;
const ORDER = Object.keys(SCREENS) as ScreenName[];

/**
 * `/admin` (K10, K11 (a)): the admin panel, a lazy chunk of its own, shown to organisation
 * administrators only (the route hides it from others; the server refuses every call of anyone
 * else). Dense and sober: every number with its unit, every time in the browser's time zone (said
 * once at the top), every destructive action confirmed with what it will do.
 */
export function AdminPanel() {
  const t = useT(adminMessages);
  const shell = useT(shellMessages);
  const services = useServices();
  const client = useOptionalChatClient();
  const api = useMemo(() => createPanelApi(services), [services]);
  const [screen, setScreen] = useState<ScreenName>('nodes');
  const Screen = SCREENS[screen];
  const list = (
    <nav aria-label={t('panelNav')} className="flex flex-col gap-2 p-3">
      <h1 className="text-lg font-semibold">{shell('adminTitle')}</h1>
      <ul className="flex flex-col gap-0.5">
        {ORDER.map((name) => (
          <li key={name}>
            <button
              type="button"
              aria-current={name === screen ? 'page' : undefined}
              className={cx(
                'focus-inset w-full rounded-md px-3 py-1.5 text-start text-md hover:bg-hover',
                name === screen && 'selected-row font-semibold',
              )}
              onClick={() => {
                setScreen(name);
              }}
            >
              {t(`screen_${name}`)}
            </button>
          </li>
        ))}
      </ul>
    </nav>
  );
  return (
    <SectionLayout
      listLabel={t('panelNav')}
      list={list}
      main={
        <div className="flex flex-col gap-3 p-6">
          <p className="text-sm text-fg-muted">{t('timeZoneNote', { zone: timeZone() })}</p>
          {client === null ? (
            <Spinner size="sm" label={t('loading')} />
          ) : (
            <AdminApiContext value={api}>
              <Screen key={screen} />
            </AdminApiContext>
          )}
        </div>
      }
    />
  );
}
