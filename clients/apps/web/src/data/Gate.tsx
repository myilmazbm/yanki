import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import { brand } from '@yanki/tokens';
import { Component, useEffect } from 'react';
import type { ErrorInfo, ReactNode } from 'react';
import { useStore } from 'zustand';
import { AppPending } from '../shell/AppPending.tsx';
import { OtherTabScreen } from '../shell/OtherTabScreen.tsx';
import { Banner, Button, Dialog, DialogClose, useT } from '../ui/index.ts';
import type { DataLayer } from './controller.ts';
import { dataMessages } from './messages.ts';

interface BoundaryProps {
  readonly onError: (error: unknown) => void;
  readonly children: ReactNode;
}

/**
 * Reports a render error of the shell or a screen (T11), then hands it on unchanged: the router's
 * error screen above shows it and offers the retry.
 */
class ReportingBoundary extends Component<BoundaryProps, { failed: boolean; error: unknown }> {
  override state = { failed: false, error: undefined as unknown };

  static getDerivedStateFromError(error: unknown) {
    return { failed: true, error };
  }

  override componentDidCatch(error: unknown, _info: ErrorInfo): void {
    this.props.onError(error);
  }

  override render() {
    if (this.state.failed) throw this.state.error;
    return this.props.children;
  }
}

function Notice({ children }: { readonly children: ReactNode }) {
  return (
    <div className="pointer-events-none fixed inset-x-0 top-0 z-(--yk-z-popover) flex justify-center p-4">
      <Banner tone="warning" className="pointer-events-auto w-full max-w-(--yk-layout-dialog-sm)">
        {children}
      </Banner>
    </div>
  );
}

/**
 * The shell gate of the chat data layer (`platform/lifecycle.ts`): the shell with the running
 * client and the directory cache while this tab is the active one; the other-tab screen while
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

  if (state.phase === 'active' && state.client !== null && state.directory !== null) {
    return (
      <>
        <ReportingBoundary
          onError={(error) => {
            layer.reportRenderError(error);
          }}
        >
          <ChatClientProvider client={state.client}>
            <DirectoryProvider cache={state.directory}>{children}</DirectoryProvider>
          </ChatClientProvider>
        </ReportingBoundary>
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
