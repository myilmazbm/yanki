// A meeting's link, opened (m5-web-meeting): a lazy chunk the calls chunk loads only when a link
// waits in this tab (`platform/meetingLink.ts`: left by the link's route, a message's body or the
// new-chat page). `/meet/<call id>#<secret>` joins that meeting (the call window then shows the
// check before joining, P40 c); `/meet` offers to create one (a title, webinar or not). A link that
// cannot be joined is said in a sentence: a wrong secret and a meeting that does not exist read the
// same, on purpose (docs/protocol.md "Toplantılar": both are 404).
import type { CallProblem, CallResult, CallsClient } from '@yanki/core/calls';
import type { Translate } from '@yanki/i18n';
import { useEffect, useRef, useState } from 'react';
import { Button, Dialog, TextField, useT } from '../../../../ui/index.ts';
import { Switch } from '../../../../ui/Switch.tsx';
import { openCallWindow } from '../../window.tsx';
import type tr from './i18n.tr.ts';
import { linkMessages } from './messages.ts';
/** `MEETING_LINK_KEY` of `platform/meetingLink.ts`, written out (a test pins it). */
export const MEETING_LINK_KEY = 'yanki.meet';

/** `Yanki:Chat:MaxGroupTitleLength`'s default: the server answers 422 above its own setting. */
const MAX_TITLE = 200;

/** A link as the route left it: join `callId` with `secret`, or create a meeting. */
export type MeetingLinkRequest =
  | { readonly kind: 'join'; readonly callId: string; readonly secret: string | undefined }
  | { readonly kind: 'create' }
  | { readonly kind: 'invalid' };

const ID = /^\p{AHex}{8}-\p{AHex}{4}-\p{AHex}{4}-\p{AHex}{4}-\p{AHex}{12}$/u;

/** Reads the route's address (`/meet`, `/meet/<id>`, `#<secret>`; a query is ignored). */
export function parseMeetingLink(href: string): MeetingLinkRequest {
  const hash = href.indexOf('#');
  const secret = hash < 0 ? undefined : href.slice(hash + 1);
  const path = (hash < 0 ? href : href.slice(0, hash)).split('?').at(0) ?? '';
  const rest = path.replace(/^\/meet\/?/, '').replace(/\/$/, '');
  if (rest === '') return { kind: 'create' };
  if (!ID.test(rest)) return { kind: 'invalid' };
  return { kind: 'join', callId: rest, secret: secret === '' ? undefined : secret };
}

/** Takes the link the route left in this tab (once). */
export function takeMeetingLink(): MeetingLinkRequest | null {
  try {
    const href = sessionStorage.getItem(MEETING_LINK_KEY);
    if (href === null) return null;
    sessionStorage.removeItem(MEETING_LINK_KEY);
    return parseMeetingLink(href);
  } catch {
    return null;
  }
}

/** The meeting catalog's translate function. */
export type MeetingTranslate = Translate<typeof tr>;

/** Why a link could not be joined, in a sentence. */
export function linkProblem(t: MeetingTranslate, problem: CallProblem): string {
  switch (problem) {
    case 'not-found':
    case 'forbidden':
      return t('linkNotFound');
    case 'ended':
      return t('linkEnded');
    case 'removed':
      return t('linkRemoved');
    case 'full':
      return t('linkFull');
    case 'media-unavailable':
      return t('linkMedia');
    case 'unavailable':
      return t('linkUnavailable');
    case 'rate-limited':
      return t('linkBusy');
    case 'network':
      return t('linkNetwork');
    case 'answered-elsewhere':
    case 'ring-not-allowed':
    case 'failed':
      return t('linkFailed');
  }
}

/**
 * Why a meeting could not be created, in a sentence. A refusal the client cannot tell apart
 * (`failed`) with a title given is the server's title limit (`422 limit_exceeded`: the client
 * sends no other malformed request, and the server's limit is configurable); without a title it
 * is a fault.
 */
export function createProblem(t: MeetingTranslate, problem: CallProblem, titled: boolean): string {
  switch (problem) {
    case 'media-unavailable':
      return t('linkMedia');
    case 'unavailable':
      return t('linkUnavailable');
    case 'rate-limited':
      return t('linkBusy');
    case 'network':
      return t('linkNetwork');
    case 'failed':
      return t(titled ? 'createTitleRefused' : 'createFailed');
    case 'not-found':
    case 'forbidden':
    case 'ended':
    case 'removed':
    case 'full':
    case 'answered-elsewhere':
    case 'ring-not-allowed':
      return t('createFailed');
  }
}

export function MeetingLink({
  calls,
  request,
  onDone,
}: {
  readonly calls: CallsClient;
  readonly request: MeetingLinkRequest;
  readonly onDone: () => void;
}) {
  const t = useT(linkMessages);
  const [problem, setProblem] = useState<string | null>(
    request.kind === 'invalid' ? t('linkNotFound') : null,
  );
  const [busy, setBusy] = useState(false);
  const [title, setTitle] = useState('');
  const [webinar, setWebinar] = useState(false);
  // In another call: leaving it is asked first (a granted seat leaves the call held before).
  const inCall = (): boolean => {
    const current = calls.getState().current;
    return current !== null && current.out === undefined;
  };
  // Joining asks at once; creating asks when the person presses "Start the meeting".
  const [asking, setAsking] = useState(() => request.kind === 'join' && inCall());

  /** The join was asked (by the link itself or by the person): once. */
  const started = useRef(false);

  const settle = (result: CallResult, failed: (problem: CallProblem) => string): void => {
    setBusy(false);
    if (result.ok) {
      openCallWindow(result.call);
      onDone();
    } else setProblem(failed(result.problem));
  };

  const join = (): void => {
    if (request.kind !== 'join') return;
    started.current = true;
    setAsking(false);
    setBusy(true);
    setProblem(null);
    void calls
      .join(request.callId, request.secret === undefined ? {} : { secret: request.secret })
      .then((result) => {
        settle(result, (p) => linkProblem(t, p));
      });
  };

  // A link is joined at once unless another call has to be left first.
  useEffect(() => {
    if (started.current || request.kind !== 'join' || asking) return;
    join();
  });

  const tooLong = Array.from(title.trim()).length > MAX_TITLE;
  const create = (confirmed = false): void => {
    if (tooLong || busy) return;
    // Starting a meeting leaves the call this device is in: asked first, as a join is.
    if (!confirmed && inCall()) {
      setAsking(true);
      return;
    }
    setAsking(false);
    setBusy(true);
    setProblem(null);
    const name = title.trim();
    void calls
      .createMeeting({ ...(name === '' ? {} : { title: name }), webinar })
      .then((result) => {
        settle(result, (p) => createProblem(t, p, name !== ''));
      });
  };

  const close = (
    <Button variant="secondary" onClick={onDone}>
      {t(problem === null ? 'linkCancel' : 'linkClose')}
    </Button>
  );
  if (request.kind === 'create')
    return (
      <Dialog
        open
        onOpenChange={(open) => {
          if (!open) onDone();
        }}
        title={t('createTitle')}
        footer={
          <>
            {close}
            <Button
              variant="primary"
              data-meeting-create=""
              disabled={busy}
              onClick={() => {
                create(asking);
              }}
            >
              {t(asking ? 'createLeaveStart' : 'createStart')}
            </Button>
          </>
        }
      >
        <form
          className="flex flex-col gap-3"
          onSubmit={(event) => {
            event.preventDefault();
            create(asking);
          }}
        >
          <TextField
            label={t('createName')}
            value={title}
            onChange={(event) => {
              setTitle(event.target.value);
            }}
            {...(tooLong ? { error: t('createNameTooLong', { max: MAX_TITLE }) } : {})}
          />
          <Switch label={t('createWebinar')} checked={webinar} onCheckedChange={setWebinar} />
          {asking ? <p className="text-sm">{t('createInCall')}</p> : null}
          {problem === null ? null : (
            <p role="alert" className="text-sm text-danger-fg">
              {problem}
            </p>
          )}
        </form>
      </Dialog>
    );
  return (
    <Dialog
      open
      onOpenChange={(open) => {
        if (!open) onDone();
      }}
      title={t('linkTitle')}
      {...(asking
        ? { description: t('linkInCall') }
        : problem === null
          ? { description: t('linkJoining') }
          : {})}
      footer={
        <>
          {close}
          {asking || (problem !== null && request.kind === 'join') ? (
            <Button variant="primary" data-meeting-join="" disabled={busy} onClick={join}>
              {t(asking ? 'linkJoin' : 'linkRetry')}
            </Button>
          ) : null}
        </>
      }
    >
      {problem === null ? null : (
        <p role="alert" data-meeting-link-problem="" className="text-sm">
          {problem}
        </p>
      )}
    </Dialog>
  );
}

/**
 * The calls chunk's entry, drawn while calls are available: opens the link waiting in this tab, and
 * every link left later (the event `MEETING_LINK_KEY`: a message's link, the new-chat page), each
 * taken once. A link left while another is shown replaces it.
 */
export function MeetingLinks({ calls }: { readonly calls: CallsClient }) {
  const [shown, setShown] = useState<{
    readonly key: number;
    readonly request: MeetingLinkRequest;
  } | null>(null);
  useEffect(() => {
    let links = 0;
    const take = (): void => {
      const request = takeMeetingLink();
      if (request !== null) setShown({ key: (links += 1), request });
    };
    take();
    addEventListener(MEETING_LINK_KEY, take);
    return () => {
      removeEventListener(MEETING_LINK_KEY, take);
    };
  }, []);
  if (shown === null) return null;
  return (
    <MeetingLink
      key={shown.key}
      calls={calls}
      request={shown.request}
      onDone={() => {
        // A link's late answer does not close the one that replaced it.
        setShown((current) => (current === shown ? null : current));
      }}
    />
  );
}
