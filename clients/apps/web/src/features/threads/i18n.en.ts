// Texts of the threads: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  replies: { one: '{count} reply', other: '{count} replies' },
  lastReply: 'last reply {time}',
  panelTitle: 'Thread',
  panelLabel: 'Thread: {name}',
  close: 'Close thread',
  loading: 'Loading the thread',
  repliesLabel: 'Message and replies',
  olderReplies: 'Show earlier replies',
  olderLoading: 'Loading earlier replies',
  failed: 'The thread could not be read from the server; the replies on this device are shown.',
  retry: 'Try again',
  missing: 'This message was not found or is no longer visible.',
  hidden:
    'The first message of these replies is from before you joined the conversation and cannot be shown.',
  noReplies: 'No replies yet. Write the first one.',
  unavailable: 'Threads become available once the server is updated.',
} satisfies TranslationOf<typeof tr>;
