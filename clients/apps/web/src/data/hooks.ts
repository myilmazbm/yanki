import type { ChatState, ConversationView } from '@yanki/core';
import { useChatSelector, useDirectoryUser } from '@yanki/hooks';
import { useCallback, useMemo, useSyncExternalStore } from 'react';
import { DESKTOP_PRESENCE_EVENT, desktopPresence } from '../platform/desktop.ts';
import { useT } from '../ui/index.ts';
import { dataMessages } from './messages.ts';

/**
 * A user's display name: the name once the directory answered, "Loading name" before (a string
 * for labels and running text; where the name is drawn on its own, `NamePlaceholder` is drawn
 * instead while `useDirectoryUser` is `undefined`), and "Unknown user" for an id the directory
 * does not know. Never an error: the directory opens with the server's feature level 3 and may
 * be unreachable for a while.
 */
export function useUserName(userId: string | undefined): string {
  const t = useT(dataMessages);
  const user = useDirectoryUser(userId);
  if (user === null) return t('userUnknown');
  return user?.displayName ?? t('userPending');
}

const NO_TEAM_NAMES: ReadonlyMap<string, string> = new Map();

/**
 * Between a channel's name and its team's wherever a channel is named outside its team's tree
 * (P20 (fz)): "Genel · Operasyon". Punctuation, the same in every language.
 */
export const TEAM_SEPARATOR = ' · ';

/**
 * A conversation's name as it is shown: `name` is the conversation's own name, `team` the name of
 * a channel's team when it is to be shown beside it (outside the team's tree, once the team list
 * has arrived), and `full` both in that order, the text that labels and running text carry.
 */
export interface ConversationTitle {
  readonly name: string;
  readonly team: string | undefined;
  readonly full: string;
}

/** A channel's name with its team's after it (the one rule's text, P20 (fz)); `name` alone without a team. */
export function nameWithTeam(name: string, team: string | undefined): string {
  return team === undefined || team === '' ? name : `${name}${TEAM_SEPARATOR}${team}`;
}

function titleOf(name: string, team: string | undefined): ConversationTitle {
  return { name, team, full: nameWithTeam(name, team) };
}

type Translate = (key: 'userPending' | 'generalChannel' | 'untitledGroup') => string;

/** The conversation's own name (see {@link useConversationNamer}). */
function bareName(view: ConversationView | undefined, peerName: string, t: Translate): string {
  if (view?.type === 'dm') return peerName;
  // Known only from a live message so far (no `/sync` row): neither kind is guessed.
  if (view !== undefined && view.type === undefined) return t('userPending');
  if (view?.title !== undefined && view.title !== '') return view.title;
  if (view?.general === true) return t('generalChannel');
  return t('untitledGroup');
}

const teamsOf = (state: ChatState): ChatState['teams'] => state.teams;

/** Two team lists name the same teams the same way (a publish rebuilds the array). */
function sameTeamNames(a: ChatState['teams'], b: ChatState['teams']): boolean {
  if (a === b) return true;
  if (a.length !== b.length) return false;
  for (let index = 0; index < a.length; index += 1) {
    const left = a[index]?.team;
    const right = b[index]?.team;
    if (left?.id !== right?.id || left?.name !== right?.name) return false;
  }
  return true;
}

/**
 * The name of the caller's team `teamId`, `undefined` while the team list has not arrived (a cold
 * start, offline from the load, below feature level 3) or for a team the caller is not in. The
 * string is selected, not the team list: a row re-renders when this name changes, not on every
 * change of the store.
 */
export function useTeamName(teamId: string | undefined): string | undefined {
  const select = useCallback(
    (state: ChatState) =>
      teamId === undefined ? undefined : teamName(state.teams.find((v) => v.team.id === teamId)),
    [teamId],
  );
  return useChatSelector(select);
}

function teamName(view: ChatState['teams'][number] | undefined): string | undefined {
  const name = view?.team.name;
  return name === undefined || name === '' ? undefined : name;
}

/**
 * A conversation's name, by one rule wherever it is shown: the other person's name for a direct
 * conversation (`peerName`), the title of a group or channel, "General" for a team's General
 * channel (it has no title on the wire), a fallback for a group without one, and "Loading name"
 * while the kind is not known yet (no `/sync` row). Outside its team's tree a channel carries its
 * team's name after its own (P20 (fz): every team has a "General"): the list's row and its menu,
 * the Ctrl+K switcher, the conversation's header, the thread panel, Activity, search, the desktop
 * notification. Inside the team's tree and on the team's page the bare name stays
 * (`inTeam`). Until the team list has arrived the bare name shows; the name follows the store.
 *
 * For a list of conversations: the namer reads every team's name (one subscription).
 */
export function useConversationTitler(): (
  view: ConversationView | undefined,
  peerName: string,
) => ConversationTitle {
  const t = useT(dataMessages);
  const teams = useChatSelector(teamsOf, sameTeamNames);
  const names = useMemo(() => {
    if (teams.length === 0) return NO_TEAM_NAMES;
    const map = new Map<string, string>();
    for (const view of teams) {
      const name = teamName(view);
      if (name !== undefined) map.set(view.team.id, name);
    }
    return map;
  }, [teams]);
  return useCallback(
    (view, peerName) =>
      titleOf(
        bareName(view, peerName, t),
        view?.type === 'channel' && view.teamId !== undefined ? names.get(view.teamId) : undefined,
      ),
    [t, names],
  );
}

/** {@link useConversationTitler}'s rule as one string (`ConversationTitle.full`). */
export function useConversationNamer(): (
  view: ConversationView | undefined,
  peerName: string,
) => string {
  const titler = useConversationTitler();
  return useCallback((view, peerName) => titler(view, peerName).full, [titler]);
}

/** Where a conversation is named: inside its team's tree (or on the team's page) a channel's name stands alone. */
export interface NameOptions {
  readonly inTeam?: boolean;
}

/**
 * {@link useConversationTitler}'s rule for one conversation, the peer's name read from the
 * directory and only this channel's team name selected (a list row's hook).
 */
export function useConversationTitle(
  view: ConversationView | undefined,
  options: NameOptions = {},
): ConversationTitle {
  const t = useT(dataMessages);
  const peerName = useUserName(view?.type === 'dm' ? view.dmPeerId : undefined);
  const team = useTeamName(
    options.inTeam !== true && view?.type === 'channel' ? view.teamId : undefined,
  );
  const name = bareName(view, peerName, t);
  return useMemo(() => titleOf(name, team), [name, team]);
}

/** {@link useConversationTitle} as one string (labels, running text). */
export function useConversationName(
  view: ConversationView | undefined,
  options: NameOptions = {},
): string {
  return useConversationTitle(view, options).full;
}

function subscribeReadable(listener: () => void): () => void {
  document.addEventListener('visibilitychange', listener);
  window.addEventListener('focus', listener);
  window.addEventListener('blur', listener);
  window.addEventListener(DESKTOP_PRESENCE_EVENT, listener);
  return () => {
    document.removeEventListener('visibilitychange', listener);
    window.removeEventListener('focus', listener);
    window.removeEventListener('blur', listener);
    window.removeEventListener(DESKTOP_PRESENCE_EVENT, listener);
  };
}

function readable(): boolean {
  if (document.visibilityState !== 'visible') return false;
  // Inside the desktop shell its word decides: the engine's focus stays "focused" in a window hidden
  // to the tray or shown behind another one. In a browser (no word) the tab's focus.
  return desktopPresence() ?? document.hasFocus();
}

/**
 * The user can read the page now: it is visible and has the focus (inside the desktop shell: the
 * shell says the window is the active one). The timeline passes it as `readable`, so messages that
 * scroll by in a background tab do not count as read.
 */
export function usePageReadable(): boolean {
  return useSyncExternalStore(subscribeReadable, readable);
}
