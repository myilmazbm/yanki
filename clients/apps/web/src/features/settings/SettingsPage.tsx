import type { LocalePreference } from '@yanki/i18n';
import type { ThemePreference } from '@yanki/tokens';
import { LogOut } from 'lucide-react';
import { useId, useState } from 'react';
import { useSession } from '../../data/index.ts';
import { SectionLayout } from '../../shell/SectionLayout.tsx';
import { useSignOut } from '../../shell/useSignOut.ts';
import {
  Button,
  setLocalePreference,
  setThemePreference,
  Spinner,
  useLocalePreference,
  useT,
  useThemePreference,
} from '../../ui/index.ts';
import { RadioGroup } from '../../ui/RadioGroup.tsx';
import { Switch } from '../../ui/Switch.tsx';
import { settingsPageMessages } from './page/messages.ts';
import { PushLine } from './push/PushLine.tsx';
import {
  requestNotifyPermission,
  setNotifyPrefs,
  useNotifyPermission,
  useNotifyPrefs,
} from './notifyPrefs.ts';
import type { NotifyContent } from './notifyPrefs.ts';

/** `/settings`: language, theme, notifications and signing out. Every change applies at once. */
export function SettingsPage() {
  const t = useT(settingsPageMessages);
  const ids = { general: useId(), notifications: useId(), account: useId() };
  const sections = [
    { id: ids.general, label: t('general') },
    { id: ids.notifications, label: t('notifications') },
    { id: ids.account, label: t('account') },
  ];
  return (
    <SectionLayout
      listLabel={t('sections')}
      list={
        <div className="flex flex-col gap-1 p-3">
          <h1 className="px-2 pb-2 text-lg font-semibold">{t('title')}</h1>
          <ul className="flex flex-col gap-0.5">
            {sections.map((section) => (
              <li key={section.id}>
                <a
                  href={`#${section.id}`}
                  className="block rounded-md px-2 py-1.5 text-md text-fg hover:bg-hover"
                >
                  {section.label}
                </a>
              </li>
            ))}
          </ul>
        </div>
      }
      main={
        <div className="flex max-w-(--yk-layout-dialog-md) flex-col gap-8 p-6">
          <General id={ids.general} />
          <Notifications id={ids.notifications} />
          <Account id={ids.account} />
        </div>
      }
    />
  );
}

function General({ id }: { readonly id: string }) {
  const t = useT(settingsPageMessages);
  const locale = useLocalePreference();
  const theme = useThemePreference();
  return (
    <section aria-labelledby={id} className="flex flex-col gap-4">
      <h2 id={id} className="text-lg font-semibold">
        {t('general')}
      </h2>
      <RadioGroup<LocalePreference>
        legend={t('language')}
        value={locale}
        onValueChange={setLocalePreference}
        options={[
          { value: 'system', label: t('languageSystem') },
          { value: 'tr', label: t('languageTr') },
          { value: 'en', label: t('languageEn') },
        ]}
      />
      <RadioGroup<ThemePreference>
        legend={t('theme')}
        value={theme}
        onValueChange={setThemePreference}
        options={[
          { value: 'system', label: t('themeSystem') },
          { value: 'light', label: t('themeLight') },
          { value: 'dark', label: t('themeDark') },
        ]}
      />
      <p className="text-sm text-fg-muted">{t('keptHere')}</p>
    </section>
  );
}

function Notifications({ id }: { readonly id: string }) {
  const t = useT(settingsPageMessages);
  const session = useSession();
  // The choice is the signed-in user's (P20 (bk)), not the browser's.
  const userId = session.status === 'signed-in' ? session.session.userId : null;
  const prefs = useNotifyPrefs(userId);
  const permission = useNotifyPermission();
  const [asking, setAsking] = useState(false);
  const blocked = permission === 'denied' || permission === 'unsupported';
  const on = prefs.enabled && permission === 'granted';

  async function turnOn() {
    // The browser's question is asked here only: on the user's own click.
    if (permission === 'default') {
      setAsking(true);
      const answer = await requestNotifyPermission();
      setAsking(false);
      if (answer !== 'granted') return;
    }
    if (userId !== null) setNotifyPrefs(userId, { enabled: true });
  }

  return (
    <section aria-labelledby={id} className="flex flex-col gap-4">
      <h2 id={id} className="text-lg font-semibold">
        {t('notifications')}
      </h2>
      <Switch
        label={t('notifyEnable')}
        description={
          permission === 'denied'
            ? t('notifyDenied')
            : permission === 'unsupported'
              ? t('notifyUnsupported')
              : t('notifyEnableHint')
        }
        checked={on}
        disabled={blocked || asking || userId === null}
        onCheckedChange={(checked) => {
          if (checked) void turnOn();
          else if (userId !== null) setNotifyPrefs(userId, { enabled: false });
        }}
      />
      {asking ? <Spinner size="sm" label={t('notifyAsking')} /> : null}
      <RadioGroup<NotifyContent>
        legend={t('notifyContent')}
        value={prefs.content}
        onValueChange={(content) => {
          if (userId !== null) setNotifyPrefs(userId, { content });
        }}
        options={[
          { value: 'full', label: t('contentFull') },
          { value: 'sender', label: t('contentSender') },
          { value: 'hidden', label: t('contentHidden'), description: t('contentHiddenHint') },
        ]}
      />
      <PushLine />
      <p className="text-sm text-fg-muted">{t('keptForYou')}</p>
    </section>
  );
}

function Account({ id }: { readonly id: string }) {
  const t = useT(settingsPageMessages);
  const session = useSession();
  const { busy, signOut } = useSignOut();
  const name = session.status === 'signed-in' ? session.session.displayName : '';
  return (
    <section aria-labelledby={id} className="flex flex-col items-start gap-3">
      <h2 id={id} className="text-lg font-semibold">
        {t('account')}
      </h2>
      {name === '' ? null : <p className="text-md">{t('signedInAs', { name })}</p>}
      <p className="text-sm text-fg-muted">{t('signOutHint')}</p>
      <div className="flex items-center gap-3">
        <Button
          variant="secondary"
          aria-disabled={busy}
          onClick={() => {
            void signOut();
          }}
        >
          <LogOut aria-hidden className="size-(--yk-size-icon-sm)" />
          {t('signOut')}
        </Button>
        {busy ? <Spinner size="sm" label={t('signingOut')} /> : null}
      </div>
    </section>
  );
}
