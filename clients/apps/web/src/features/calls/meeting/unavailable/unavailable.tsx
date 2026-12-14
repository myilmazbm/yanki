// A meeting's link where meetings do not exist (P43 d): a small lazy chunk the calls' loader
// fetches once the page is idle, at every feature level (a check of its own in the first load
// would cost more there than the allowance left). Where calls are not announced to this connection
// (below feature level 5, or no media node: the calls chunk does not take a link then), a link
// waiting in the tab (`platform/meetingLink.ts`) is removed, so its secret does not stay in the
// tab's storage, and the person is told once. Where they are announced it draws nothing and leaves
// the link to the calls chunk.
import type { ChatClient } from '@yanki/core';
import { useEffect, useState } from 'react';
import { useChatClient } from '../../../../data/index.ts';
import { Banner, useT } from '../../../../ui/index.ts';
import { unavailableMessages } from './messages.ts';

/**
 * `MEETING_LINK_KEY` of `platform/meetingLink.ts`, written out: the first load exports nothing more
 * for this chunk (a test pins the copies).
 */
export const MEETING_LINK_KEY = 'yanki.meet';

/**
 * `CALLS_LEVEL` of `features/calls/loader.tsx` (the core's `CALLS_FEATURE_LEVEL`), written out. The
 * new-chat page has its own copy of this and of `callsAnnounced`: a module both lazy parts imported
 * would become a chunk of its own, one more request on every page (a test pins the copies).
 */
export const MEETINGS_LEVEL = 5;

/**
 * Whether calls are announced to this connection, as the calls entry's `available` reads it: the
 * effective feature level is 5 or more and the node's `Welcome` says `callsEnabled`. `undefined`
 * while the connection is not open (its `Welcome` is not known then).
 */
export function callsAnnounced(chat: ChatClient): boolean | undefined {
  const welcome = chat.ws.welcome;
  if (welcome === null) return undefined;
  return (
    chat.store.getState().featureLevel >= MEETINGS_LEVEL && welcome.limits?.callsEnabled === true
  );
}

/** Removes the waiting link (its secret goes with it); whether there was one. */
function dropMeetingLink(): boolean {
  try {
    if (sessionStorage.getItem(MEETING_LINK_KEY) === null) return false;
    sessionStorage.removeItem(MEETING_LINK_KEY);
    return true;
  } catch {
    return false;
  }
}

/** The sentence, once, after the waiting link was removed; nothing otherwise. */
export function MeetingsUnavailable() {
  const t = useT(unavailableMessages);
  const chat = useChatClient();
  const [told, setTold] = useState(false);
  useEffect(() => {
    // Read now, at every Welcome (the store has taken its level by then) and whenever a link is
    // left: nothing is decided while the connection is not open.
    const check = (): void => {
      if (callsAnnounced(chat) === false && dropMeetingLink()) setTold(true);
    };
    check();
    const off = chat.ws.on('welcome', check);
    addEventListener(MEETING_LINK_KEY, check);
    return () => {
      off();
      removeEventListener(MEETING_LINK_KEY, check);
    };
  }, [chat]);
  if (!told) return null;
  return (
    <div className="pointer-events-none fixed inset-x-0 top-0 z-(--yk-z-popover) flex justify-center p-4">
      <Banner
        className="pointer-events-auto w-full max-w-(--yk-layout-dialog-sm)"
        onDismiss={() => {
          setTold(false);
        }}
      >
        <span data-meeting-unavailable="">{t('meetingsUnavailable')}</span>
      </Banner>
    </div>
  );
}
