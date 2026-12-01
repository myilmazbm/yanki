import { ChatClientProvider, DirectoryProvider, DraftProvider } from '@yanki/hooks';
import { brand } from '@yanki/tokens';
import { useEffect } from 'react';
import type { ReactNode } from 'react';
import { useStore } from 'zustand';
import { AppPending } from '../shell/AppPending.tsx';
import { OtherTabScreen } from '../shell/OtherTabScreen.tsx';
import { Banner, Button, Dialog, DialogClose, useT } from '../ui/index.ts';
import type { DataLayer } from './controller.ts';
import { dataMessages } from './messages.ts';
import { OutdatedContext } from './outdated.ts';

function Notice({
  children,
  action,
}: {
  readonly children: ReactNode;
  readonly action?: ReactNode;
}) {
  return (
    <div className="pointer-events-none fixed inset-x-0 top-0 z-(--yk-z-popover) flex justify-center p-4">
      <Banner
        tone="warning"
        className="pointer-events-auto w-full max-w-(--yk-layout-dialog-sm)"
        {...(action === undefined ? {} : { action })}
      >
        {children}
      </Banner>
    </div>
  );
}

/**
 * The shell gate of the chat data layer (`platform/lifecycle.ts`): the shell with the running
 * client, the directory cache and the drafts while this tab is the active one; the other-tab screen while
 * another tab is; a pending screen while the engine starts or stops. It also holds the sign-out
 * warning about operations not sent yet.
 */
export function DataGate({
  layer,
  children,
}: {
  readonly layer: DataLayer;
  readonly children: ReactNode;
}) {
  const t = useT(dataMessages);
  const state = useStore(layer.state);
  useEffect(() => layer.gateMounted(), [layer]);
  const product = { product: brand.name };

  if (
    state.phase === 'active' &&
    state.client !== null &&
    state.directory !== null &&
    state.drafts !== null
  ) {
    return (
      <>
        {/* Out of date (a newer version took the store over): said first, the shell stays drawn
            under it so what was typed can still be read and copied before the reload. */}
        {state.outdated ? (
          <Notice
            action={
              <Button
                size="sm"
                onClick={() => {
                  window.location.reload();
                }}
              >
                {t('reload')}
              </Button>
            }
          >
            {t('outdated', product)}
          </Notice>
        ) : null}
        {/* A render error below is caught and reported by the router's error components
            (platform/errors.ts). */}
        <ChatClientProvider client={state.client}>
          <DirectoryProvider cache={state.directory}>
            <DraftProvider drafts={state.drafts}>
              <OutdatedContext value={state.outdated}>{children}</OutdatedContext>
            </DraftProvider>
          </DirectoryProvider>
        </ChatClientProvider>
        <Dialog
          open={state.confirmingSignOut}
          onOpenChange={(open) => {
            if (!open) layer.answerSignOut(false);
          }}
          title={t('pendingTitle')}
          description={t('pendingBody')}
          footer={
            <>
              <DialogClose>
                <Button variant="ghost">{t('pendingStay')}</Button>
              </DialogClose>
              <Button
                variant="danger"
                onClick={() => {
                  layer.answerSignOut(true);
                }}
              >
                {t('pendingSignOut')}
              </Button>
            </>
          }
        >
          {null}
        </Dialog>
      </>
    );
  }

  if (state.phase === 'other-tab' || state.phase === 'taking-over') {
    return (
      <>
        <OtherTabScreen onUseHere={layer.takeOver} busy={state.phase === 'taking-over'} />
        {state.takeoverWaiting ? <Notice>{t('takeoverWaiting', product)}</Notice> : null}
        {state.takeoverFailed ? <Notice>{t('takeoverFailed', product)}</Notice> : null}
      </>
    );
  }

  return (
    <>
      <AppPending />
      {state.blocked ? <Notice>{t('storageBlocked', product)}</Notice> : null}
    </>
  );
}
