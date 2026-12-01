// Texts of finding people and starting a conversation: English, key for key with the source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  title: 'New chat',
  back: 'Back to the chats',
  searchLabel: 'Search people',
  searchHint: 'Type the beginning of a name or a user name.',
  results: 'People found',
  searching: 'Searching…',
  noResults: 'Nobody has this name.',
  resultCount: {
    '=0': 'Nobody found.',
    one: '{count} person found.',
    other: '{count} people found.',
  },
  searchFailed: 'The search failed. Try again in a moment.',
  searchRateLimited: 'Too many searches. Wait a moment and try again.',
  unavailable: 'People search becomes available when the server is updated.',
  online: 'online',
  offline: 'offline',
  selected: 'Selected people',
  nobodySelected: 'Select one or more people to start a chat.',
  remove: 'Remove {name}',
  added: '{name} added.',
  removed: '{name} removed.',
  groupName: 'Group name',
  groupNameHint: 'A chat with more than one person is a group; give it a name.',
  groupNameTooLong: 'A group name has at most {max} characters.',
  startChat: 'Start the chat',
  createGroup: 'Create the group',
  starting: 'Starting…',
  startFailed: 'The chat could not be started. Try again.',
  startRateLimited: 'Too many chats started in a short time. Wait a moment and try again.',
  startOverLimit: 'The group name or the number of people is over the limit.',
  startNotFound: 'One of the selected people can no longer be found.',
} satisfies TranslationOf<typeof tr>;
