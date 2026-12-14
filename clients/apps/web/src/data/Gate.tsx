import { ChatClientProvider, DirectoryProvider, DraftProvider } from '@yanki/hooks';
import { brand } from '@yanki/tokens';
import { useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { useStore } from 'zustand';
import { AppPending } from '../shell/AppPending.tsx';
import { lazyPart } from '../shell/lazyPart.ts';
import { OtherTabScreen } from '../shell/OtherTabScreen.tsx';
import { Banner, Button, Dialog, DialogClose, Logo, useT } from '../ui/index.ts';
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

function reload(): void {
  window.location.reload();
}

/**
 * In place of the other-tab screen when this tab is out of date: the reload instead of "use here"
 * (laid out like that screen, and it takes focus the same way).
 */
function OutdatedScreen({
  title,
  body,
  action,
}: Readonly<Record<'title' | 'body' | 'action', string>>) {
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    heading.current?.focus();
  }, []);
  return (
    <main className="flex min-h-dvh items-center justify-center bg-canvas p-4 text-fg">
      <div className="flex w-full max-w-(--yk-layout-dialog-sm) flex-col items-center gap-4 rounded-xl border border-line bg-surface p-6 text-center shadow-popover">
        <Logo decorative className="size-(--yk-size-control-lg)" />
        <h1 ref={heading} tabIndex={-1} className="text-xl font-semibold">
          {title}
        </h1>
        <p className="text-md text-fg-muted">{body}</p>
        <Button variant="primary" onClick={reload}>
          {action}
        </Button>
      </div>
    </main>
  );
}

/**
 * The take-over question's code (`takeover/CallQuestion.tsx`, with its texts): out of the first
 * load, loaded only when another tab answers "in a call" to this tab's "use here".
 */
const callQuestionPart = lazyPart('CallQuestion', () =>
  import('./takeover/CallQuestion.tsx').then((module) => module.CallQuestion),
);
const CallQuestion = callQuestionPart.Component;

/**
 * Asks the person before this tab takes the app over from a tab in a call (`open`). Its code loads
 * when the question is first needed; once loaded it stays drawn (its dialog closes as dialogs do).
 * Code that cannot be loaded asks nothing and takes nothing: the question is dropped (the other
 * tab keeps the app and its call) and the take-over's failure note says to try again; the next
 * "use here" asks again and tries the code again.
 */
function TakeoverQuestion({
  layer,
  open,
  taking,
  failedNote,
}: {
  readonly layer: DataLayer;
  readonly open: boolean;
  /** A new "use here" is on its way: an earlier failure note goes. */
  readonly taking: boolean;
  readonly failedNote: string;
}) {
  const [loaded, setLoaded] = useState(false);
  const [failed, setFailed] = useState(false);
  if (failed && (open || taking)) setFailed(false);
  useEffect(() => {
    if (!open) return undefined;
    let live = true;
    void callQuestionPart.preload().then((ok) => {
      if (!live) return;
      if (ok) {
        setLoaded(true);
      } else {
        layer.dismissCallQuestion();
        setFailed(true);
      }
    });
    return () => {
      live = false;
    };
  }, [open, layer]);
  return (
    <>
      {loaded ? (
        <CallQuestion
          open={open}
          onStay={layer.dismissCallQuestion}
          onTake={layer.confirmTakeOver}
        />
      ) : null}
      {failed ? <Notice>{failedNote}</Notice> : null}
    </>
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
              <Button size="sm" onClick={reload}>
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

  if (state.phase === 'other-tab' && state.outdated) {
    return (
      <OutdatedScreen
        title={t('outdatedTitle')}
        body={t('outdatedTab', product)}
        action={t('reload')}
      />
    );
  }

  if (state.phase === 'other-tab' || state.phase === 'taking-over') {
    return (
      <>
        <OtherTabScreen onUseHere={layer.takeOver} busy={state.phase === 'taking-over'} />
        {state.takeoverWaiting ? <Notice>{t('takeoverWaiting', product)}</Notice> : null}
        {state.takeoverFailed ? <Notice>{t('takeoverFailed', product)}</Notice> : null}
        {/* M5 (T13): a call runs in the active tab; taking over ends it, so the person decides. */}
        <TakeoverQuestion
          layer={layer}
          open={state.callElsewhere}
          taking={state.phase === 'taking-over'}
          failedNote={t('takeoverFailed', product)}
        />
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
