// "X started a meeting" (docs/protocol.md "Toplantılar", docs/m5-plan.md T11): a meeting that
// starts in a conversation rings nobody, so its members get one ordinary notification, through the
// path of the call notices (`../notices.ts`: the person's switch and content choice, the shell, the
// browser). Draws nothing. A lazy chunk of the calls (`RingLayer.tsx` loads it once calls run).
//
// Who is told: a member at the conversation's level "all", not muted (a start mentions nobody, so
// the level "mentions" is not told); not the starter, not someone in the meeting on any device, not
// someone reading that conversation now (its band says it). Once per call for the running session:
// the ids seen are kept with the calls entry, so a repeated hint, the read after a reconnect or this
// part drawn again add nothing. The first list a page reads is not announced: a meeting that began
// before this page's connection opened (both times are the server's) is what the page found, not
// news, also after a reload and in a tab that took the application over. One that began while the
// connection was cut is announced when the page is back, as a missed message is.
//
// The notification has the call's id for its tag: a message of the conversation does not replace it.
// It goes when the meeting ends, or when the person joins or reads the conversation (inside the
// desktop shell it cannot be withdrawn). The end's card stays silent (`settings/notifier.ts`).
import type { ChatClient } from '@yanki/core';
import type { CallsClient, CallView } from '@yanki/core/calls';
import { normalizeId } from '@yanki/hooks';
import { brand } from '@yanki/tokens';
import { useEffect, useRef } from 'react';
import { useChatClient, useConversationNamer, useDirectoryCache } from '../../../../data/index.ts';
import { useT } from '../../../../ui/index.ts';
import type { CallsContext, onCloseNotices } from '../../session.ts';
import type { nameWithin } from '../names.ts';
import type { Shown } from '../notices.ts';
import type { RingEnvironment } from '../RingLayer.tsx';
import { startsMessages } from './messages.ts';

/**
 * A conversation learnt of from a live frame has no `/sync` row yet: its mute and level are not
 * known. The row is waited for this long (as the message notifier waits); without it nothing is
 * said, since nobody can tell whether the person wants it.
 */
const ROW_WAIT_MS = 5_000;

/** What outlives this part: one per calls entry (a session). */
interface Session {
  /** The server's time (epoch ms) at which the page's connection opened. */
  readonly since: number;
  readonly known: Set<string>;
  readonly shown: Map<string, Shown>;
}

const sessions = new WeakMap<CallsClient, Session>();

function sessionOf(calls: CallsClient, client: ChatClient): Session {
  let session = sessions.get(calls);
  if (session === undefined) {
    const opened = client.ws.welcome?.serverTime;
    session = {
      since:
        opened === undefined
          ? Date.now()
          : Number(opened.seconds) * 1000 + Math.floor(opened.nanos / 1e6),
      known: new Set(),
      shown: new Map(),
    };
    sessions.set(calls, session);
  }
  return session;
}

function rowOf(client: ChatClient, conversationId: string) {
  const id = normalizeId(conversationId);
  const view = client.store.getState().conversations.find((entry) => normalizeId(entry.id) === id);
  return view?.synced === true ? view : undefined;
}

/** Resolves once the conversation's row is here, or after {@link ROW_WAIT_MS}. */
function rowArrived(client: ChatClient, conversationId: string): Promise<void> {
  if (rowOf(client, conversationId) !== undefined) return Promise.resolve();
  return new Promise((resolve) => {
    const finish = (): void => {
      off();
      clearTimeout(timer);
      resolve();
    };
    const timer = setTimeout(finish, ROW_WAIT_MS);
    const off = client.store.subscribe(() => {
      if (rowOf(client, conversationId) !== undefined) finish();
    });
  });
}

/**
 * What the ring's layer hands over: this part imports nothing that runs from the calls' idle chunk
 * (an import back into it splits that chunk into pieces its size line does not count).
 */
export interface MeetingStartsProps {
  readonly calls: CallsClient;
  readonly context: CallsContext;
  readonly environment: RingEnvironment;
  /** A person's name, within the bound of a notification (`../names.ts`). */
  readonly nameWithin: typeof nameWithin;
  /** `session.ts`: the session is over, what it showed is closed. */
  readonly onCloseNotices: typeof onCloseNotices;
}

export function MeetingStarts({
  calls,
  context,
  environment,
  nameWithin,
  onCloseNotices,
}: MeetingStartsProps): null {
  const t = useT(startsMessages);
  const client = useChatClient();
  const directory = useDirectoryCache();
  const namer = useConversationNamer();
  // Read when a notification is made (the language may have changed since the start).
  const live = useRef({ t, namer });
  useEffect(() => {
    live.current = { t, namer };
  }, [t, namer]);

  useEffect(() => {
    const { since, known, shown } = sessionOf(calls, client);
    let ended = false;
    /** Read through a function: it changes across awaits. */
    const over = (): boolean => ended;

    /** The conversation is on the screen and the person sees the page. */
    const reading = (conversationId: string): boolean =>
      environment.seen() &&
      normalizeId(window.location.pathname).includes(normalizeId(conversationId));

    /** The call as it is now, while its start is still news to this person. */
    const news = (id: string): CallView | undefined => {
      const call = calls.getState().calls.find((entry) => entry.id === id);
      return call?.conversationId === undefined ||
        call.startedByMe ||
        call.me !== 'none' ||
        call.here ||
        reading(call.conversationId)
        ? undefined
        : call;
    };
    const wanted = (conversationId: string): boolean => {
      const row = rowOf(client, conversationId);
      return row !== undefined && row.muted !== true && (row.notifyLevel ?? 'all') === 'all';
    };

    const tell = async (id: string, conversationId: string, startedBy: string): Promise<void> => {
      await rowArrived(client, conversationId);
      if (over() || !wanted(conversationId)) return;
      const [policy, name] = await Promise.all([
        environment.policy(),
        nameWithin(directory, startedBy),
      ]);
      // It may have ended, or the person joined it, opened it or muted it meanwhile.
      if (over() || news(id) === undefined || !wanted(conversationId)) return;
      const { t: words, namer: conversationName } = live.current;
      const { userId } = client.store.getState();
      const content = policy.content(userId);
      const notice = environment.show(policy, userId, {
        ...(content === 'hidden'
          ? { title: brand.name, body: words('startedHidden') }
          : {
              title: conversationName(rowOf(client, conversationId), name ?? brand.name),
              body:
                content === 'sender'
                  ? words('startedNoName')
                  : words('started', { name: name ?? words('someone') }),
            }),
        tag: id,
        silent: false,
        ring: false,
        kind: 'message',
        conversationId,
        onClick: () => {
          window.focus();
          void context.router.navigate({
            to: '/chat/$conversationId',
            params: { conversationId },
          });
        },
      });
      if (notice !== null) shown.set(id, notice);
    };

    const look = (): void => {
      for (const call of calls.getState().calls) {
        const { id, conversationId, startedAt } = call;
        if (call.kind !== 'meeting' || conversationId === undefined || known.has(id)) continue;
        known.add(id);
        // A hint carries no times (it is the start itself); a read does.
        if (startedAt !== undefined && Date.parse(startedAt) <= since) continue;
        if (news(id) !== undefined) void tell(id, conversationId, call.startedBy);
      }
      for (const [id, notice] of shown) {
        if (news(id) !== undefined) continue;
        notice.close();
        shown.delete(id);
      }
    };

    const offs = [
      calls.subscribe(look),
      environment.onSeenChange(look),
      // Opening the conversation inside the focused page changes only the address.
      context.router.subscribe('onResolved', look),
      onCloseNotices(() => {
        for (const notice of shown.values()) notice.close();
        shown.clear();
      }),
    ];
    look();
    return () => {
      ended = true;
      for (const off of offs) off();
    };
  }, [calls, client, directory, context, environment, nameWithin, onCloseNotices]);

  return null;
}
