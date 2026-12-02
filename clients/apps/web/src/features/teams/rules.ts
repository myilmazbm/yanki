import { foldName } from '@yanki/core';
import type { Channel, ConversationRole, Team, TeamRole } from '@yanki/core';

/**
 * The rule table of docs/protocol.md "Takımlar ve kanallar" (T5, P4, P13 (a), P15 (a)) as the
 * screens read it: a control exists only for the role the table gives it. The server decides; a
 * guess that was wrong (a role changed meanwhile) comes back as its refusal and the screen says so.
 */

/** What the screens know about the caller and one channel. */
export interface ChannelAccess {
  /** The caller's team role. */
  readonly teamRole: TeamRole;
  /** The caller is a member of the channel. */
  readonly isMember: boolean;
  /** The caller's stored channel role, when a member. */
  readonly storedRole?: ConversationRole | undefined;
  readonly general: boolean;
  readonly visibility: Channel['visibility'];
}

/**
 * The effective channel role: the stored one, or `owner` when the caller owns the team (P4). A team
 * owner who is not a member has the effective role for writes to the channel object only.
 */
export function effectiveChannelRole(access: ChannelAccess): ConversationRole | undefined {
  if (access.teamRole === 'owner') return 'owner';
  return access.isMember ? access.storedRole : undefined;
}

function moderates(role: ConversationRole | undefined): boolean {
  return role === 'owner' || role === 'admin';
}

/** Name and topic: effective `owner` or `admin`; a team owner needs no membership. Never General's name. */
export function canEditChannel(access: ChannelAccess): boolean {
  return moderates(effectiveChannelRole(access));
}

/** Renaming: as {@link canEditChannel}, but General's name never changes (it has none). */
export function canRenameChannel(access: ChannelAccess): boolean {
  return !access.general && canEditChannel(access);
}

/** Archiving and unarchiving: as {@link canEditChannel}; General cannot be archived. */
export function canArchiveChannel(access: ChannelAccess): boolean {
  return !access.general && canEditChannel(access);
}

/**
 * Adding people and removing others: membership of the channel and an effective `owner` or
 * `admin`. General follows the team (everyone of the team is in it; nobody is removed from it).
 */
export function canManageChannelMembers(access: ChannelAccess): boolean {
  return access.isMember && !access.general && moderates(effectiveChannelRole(access));
}

/** Giving and taking the channel admin role: membership and an effective `owner` (General too). */
export function canSetChannelAdmins(access: ChannelAccess): boolean {
  return access.isMember && effectiveChannelRole(access) === 'owner';
}

/**
 * Whether a member row may be removed or have its role changed by a manager: never the channel's
 * stored owner (P15 (a)) and never the caller (leaving is its own action).
 */
export function isManageableMember(
  member: { readonly userId: string; readonly role: ConversationRole },
  selfId: string | null,
): boolean {
  return member.role !== 'owner' && member.userId !== selfId;
}

/** Reading the content and the member list: membership only (a team owner too, P4). */
export function canReadChannel(access: ChannelAccess): boolean {
  return access.isMember;
}

/** Joining: an open channel the caller is not in (a team member; archived channels too). */
export function canJoinChannel(access: ChannelAccess): boolean {
  return !access.isMember && access.visibility === 'public';
}

/** Leaving: a member, never General (leaving the team leaves General). */
export function canLeaveChannel(access: ChannelAccess): boolean {
  return access.isMember && !access.general;
}

/** The team's name and description, adding and removing members, team roles: the team owner. */
export function canManageTeam(teamRole: TeamRole): boolean {
  return teamRole === 'owner';
}

/**
 * A name as the duplicate rules compare it: the product's folding (docs/protocol.md "Katlama":
 * case and the Turkish letters, so "GENEL", "genel" and "Genel" are one name, as are "İşler",
 * "isler" and "IŞLER"), white space at the ends dropped and every run inside it one space.
 */
export function foldTitle(text: string): string {
  return foldName(text).replace(/\s+/gu, ' ').trim();
}

/**
 * A channel of the team that already carries `title` (P20 (fz), client side only): the first
 * channel of `known`, in its order, whose shown name folds as the title does. `known` is what this
 * client knows of the team: the team page's channel list (the open channels the caller has not
 * joined included, and for a team owner the private ones) and the channels of the caller's tree.
 * A private channel the caller cannot see is in neither, so it never blocks and is never named.
 * `generalName` is the General channel's shown name (it has no title on the wire).
 */
export function sameNamedChannel(
  title: string,
  known: readonly Channel[],
  generalName: string,
): Channel | undefined {
  const wanted = foldTitle(title);
  if (wanted === '') return undefined;
  return known.find(
    (channel) => foldTitle(channel.general ? generalName : (channel.title ?? '')) === wanted,
  );
}

/** The caller's teams that already carry `name` (folded as {@link foldTitle}): a note, never a block (P20 (au)). */
export function sameNamedTeams(name: string, teams: readonly Team[]): readonly Team[] {
  const wanted = foldTitle(name);
  if (wanted === '') return [];
  return teams.filter((team) => foldTitle(team.name) === wanted);
}
