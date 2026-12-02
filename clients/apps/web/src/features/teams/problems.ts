import { isYankiApiError, isYankiFeatureLevelError } from '@yanki/core';
import { isHttpAnswer } from '../../data/reconnect.ts';
import type { TeamsTranslate } from './messages.ts';
import type tr from './i18n.tr.ts';

type TeamsKey = keyof typeof tr;

/** Which action failed: the 403 and 404 of each action mean a different thing to the user. */
export type TeamAction =
  | 'createTeam'
  | 'editTeam'
  | 'addTeamMembers'
  | 'removeTeamMember'
  | 'setTeamRole'
  | 'leaveTeam'
  | 'createChannel'
  | 'editChannel'
  | 'archiveChannel'
  | 'joinChannel'
  | 'leaveChannel'
  | 'addChannelMembers'
  | 'removeChannelMember'
  | 'setChannelRole'
  | 'load';

/**
 * A refusal or failure told in the screen's words, not as a status code (docs/protocol.md "HTTP
 * API (M3)": `403` a role that is not enough, `404` a team or channel the caller may not see or a
 * person who cannot be added, `422` a length or count limit, `429` the management bucket).
 */
export function problemText(t: TeamsTranslate, action: TeamAction, error: unknown): string {
  if (isYankiFeatureLevelError(error)) return t('unavailable');
  if (!isYankiApiError(error) || error.reason !== 'http') return t('failedNetwork');
  const adding = action === 'addTeamMembers' || action === 'addChannelMembers';
  const status = error.status ?? 0;
  if (status === 429) {
    const seconds = Math.max(1, Math.ceil((error.retryAfterMs ?? 1000) / 1000));
    return t('rateLimited', { seconds });
  }
  if (status === 422)
    return action === 'createChannel'
      ? t('limitChannel')
      : adding
        ? t('limitPeople')
        : t('limitText');
  if (status === 403) return t(FORBIDDEN[action] ?? 'forbidden');
  if (status === 404) return adding ? t('notFoundPeople') : t('notFound');
  if (status === 400) return t('badRequest');
  return t('failed');
}

/**
 * A list that could not be read (the team's members or channels, a channel's members). While the
 * connection is gone and the server gave no answer, the list waits and says so: it is read again
 * by itself when the connection returns (P20 (ha) 5, the group dialog's waiting text; the group
 * dialog also retries a failure that got an answer, which rule holds is open for the lead).
 * Otherwise the failure in the screen's words, with "Try again".
 */
export function loadProblemText(
  t: TeamsTranslate,
  error: unknown,
  online: boolean,
  offline: 'membersLoadOffline' | 'channelsLoadOffline',
): string {
  return !online && !isHttpAnswer(error) ? t(offline) : problemText(t, 'load', error);
}

/** The 403 of an action whose refusal has its own reason. */
const FORBIDDEN: Partial<Record<TeamAction, TeamsKey>> = {
  createTeam: 'forbiddenCreateTeam',
  joinChannel: 'forbiddenJoinPrivate',
  setTeamRole: 'forbiddenLastOwner',
  removeChannelMember: 'forbiddenChannelMember',
  setChannelRole: 'forbiddenChannelMember',
};
