import { useNavigate } from '@tanstack/react-router';
import type { Channel, ChatClient, ChatState, ConversationView, Team } from '@yanki/core';
import { normalizeId, sameItems } from '@yanki/hooks';
import { useCallback, useState } from 'react';
import { useChatClient, useChatSelector } from '../../data/index.ts';
import { announce, Banner, Button, useT } from '../../ui/index.ts';
import { teamsMessages } from './messages.ts';
import { problemText } from './problems.ts';
import { canJoinChannel, foldTitle } from './rules.ts';

/**
 * The client-side narrowing of same-named channels in one team (P20 (fz), (gy) 1; the server rule
 * is M4's): a create or a rename is checked against the team's channel list read again at that
 * moment, and a channel created meanwhile by someone else under the same name is told to its
 * creator afterwards.
 */

/** The server's channel page at its largest (`limit` 1–200). */
const CHECK_PAGE = 200;
/** A team holds at most `Yanki:Teams:MaxChannelsPerTeam` channels (1,000 by default): a bound. */
const CHECK_PAGES = 50;

/** The second read of a duplicate check failed: nothing was created or renamed. */
export class NameCheckFailed extends Error {
  constructor(cause: unknown) {
    super('the team channel list could not be read', { cause });
    this.name = 'NameCheckFailed';
  }
}

/**
 * Every channel of the team the caller may see, read now (all pages). A failure is a
 * {@link NameCheckFailed}: the caller does not go on without the check.
 */
export async function readTeamChannels(
  client: ChatClient,
  teamId: string,
): Promise<readonly Channel[]> {
  const items: Channel[] = [];
  try {
    let cursor: string | undefined;
    for (let page = 0; page < CHECK_PAGES; page++) {
      const read = await client.teamsApi.channels(
        teamId,
        cursor === undefined ? { limit: CHECK_PAGE } : { limit: CHECK_PAGE, cursor },
      );
      items.push(...read.items);
      cursor = read.nextCursor;
      if (cursor === undefined) break;
    }
  } catch (error) {
    throw new NameCheckFailed(error);
  }
  return items;
}

/** The channels of a team in the caller's tree, as the duplicate rule reads them. */
function treeChannels(teamId: string) {
  return (state: ChatState): readonly ConversationView[] =>
    state.conversations.filter((view) => view.type === 'channel' && view.teamId === teamId);
}

/** A tree channel as the team page's list would show it (enough for the duplicate rule). */
function fromTree(view: ConversationView, teamId: string): Channel {
  return {
    id: view.id,
    teamId,
    ...(view.title === undefined ? {} : { title: view.title }),
    visibility: view.visibility ?? 'public',
    general: view.general === true,
    archived: view.archived === true,
    memberCount: 0,
    isMember: true,
  };
}

/**
 * What this client knows of a team's channels for the duplicate rule: the list read last at a
 * submit (`fresh`, the newest), the team page's list, and the channels of the caller's tree, each
 * channel once (the first source wins).
 */
export function useKnownChannels(
  teamId: string,
  lists: readonly (readonly Channel[])[],
): readonly Channel[] {
  const tree = useChatSelector(
    useCallback((state: ChatState) => treeChannels(teamId)(state), [teamId]),
    sameItems,
  );
  const seen = new Set<string>();
  const known: Channel[] = [];
  for (const channel of [...lists.flat(), ...tree.map((view) => fromTree(view, teamId))]) {
    if (seen.has(channel.id)) continue;
    seen.add(channel.id);
    known.push(channel);
  }
  return known;
}

/** The shown name of a channel (General has no title on the wire). */
export function useChannelName(): (channel: Channel) => string {
  const t = useT(teamsMessages);
  return (channel) => (channel.general ? t('general') : (channel.title ?? ''));
}

/**
 * Another channel of the team created before the channel `createdId` (titled `title`) under the
 * same folded name, from a list read after the create. Conversation ids are UUIDv7 (time ordered),
 * so "before" is the id's order: of two same-named channels only the creator of the newer one is
 * told (the older one was there first).
 */
export function olderNamesake(
  createdId: string,
  title: string,
  channels: readonly Channel[],
  generalName: string,
): Channel | undefined {
  const wanted = foldTitle(title);
  if (wanted === '') return undefined;
  const id = normalizeId(createdId);
  return channels.find(
    (channel) =>
      normalizeId(channel.id) < id &&
      foldTitle(channel.general ? generalName : (channel.title ?? '')) === wanted,
  );
}

/**
 * The warning that a channel of the team already carries the name, with the way to it: "Kanala
 * git" when the caller is in it, "Katıl" when it is open to them, nothing else (a private channel
 * a team owner sees is named, not offered). `onLeave` closes the dialog before the navigation.
 */
export function SameNamedChannelBanner({
  team,
  channel,
  text,
  onLeave,
}: {
  readonly team: Team;
  readonly channel: Channel;
  readonly text: string;
  readonly onLeave: () => void;
}) {
  const t = useT(teamsMessages);
  const client = useChatClient();
  const navigate = useNavigate();
  const shownName = useChannelName();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function goTo(): Promise<void> {
    onLeave();
    await navigate({
      to: '/teams/channel/$conversationId',
      params: { conversationId: channel.id },
    });
  }

  async function join(): Promise<void> {
    setBusy(true);
    setError(null);
    try {
      await client.joinChannel(channel.id);
      announce(t('joined', { name: shownName(channel) }));
      await goTo();
    } catch (failure) {
      const message = problemText(t, 'joinChannel', failure);
      setError(message);
      announce(message, 'assertive');
    } finally {
      setBusy(false);
    }
  }

  const action = channel.isMember ? (
    <Button size="sm" onClick={() => void goTo()}>
      {t('goToChannel')}
    </Button>
  ) : canJoinChannel({
      teamRole: team.role,
      isMember: false,
      general: channel.general,
      visibility: channel.visibility,
    }) ? (
    <Button size="sm" disabled={busy} onClick={() => void join()}>
      {t('join')}
    </Button>
  ) : undefined;

  return (
    <>
      <Banner tone="warning" action={action}>
        {text}
      </Banner>
      {error === null ? null : <Banner tone="danger">{error}</Banner>}
    </>
  );
}
