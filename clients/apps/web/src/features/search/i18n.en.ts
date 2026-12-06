// Texts of message search: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  title: 'Search messages',
  loading: 'Loading…',
  unavailable: 'Message search becomes available once the server is updated.',
  fieldLabel: 'Words to search for',
  fieldHint:
    'Words, file names and "quoted phrases"; the filters from:, in:, after:, before:, has:file can be typed too.',
  submit: 'Search',
  filters: 'Filters',
  filterCount: { one: '{count} on', other: '{count} on' },
  inLabel: 'Conversation',
  inAll: 'All conversations',
  fromLabel: 'Sender',
  fromHint: 'At most {max} people; messages of any of them are found.',
  afterLabel: 'From day',
  untilLabel: 'To day (included)',
  timeZoneNote: 'Days follow this computer’s time zone ({zone}).',
  hasFileLabel: 'Only messages with files',
  personPending: 'Person',
  unresolvedTitle: 'Some filters were not understood and were left out of the search',
  unresolvedFrom: '{value}: no single person has this name. Pick the sender with the control.',
  unresolvedIn: '{value}: no single conversation has this name. Pick it with the control.',
  unresolvedDate:
    '{value}: the date could not be read. Type DD.MM.YYYY, YYYY-MM-DD, today or yesterday.',
  unresolvedHas: '{value}: not understood. Type has:file for messages with files.',
  resultsLabel: 'Search results',
  searching: 'Searching…',
  resultCount: { '=0': 'No results.', one: '{count} result.', other: '{count} results.' },
  resultCountMore: {
    one: '{count} result shown; more follow as you scroll down.',
    other: '{count} results shown; more follow as you scroll down.',
  },
  retry: 'Try again',
  loadMore: 'More results',
  endOfResults: 'No more results.',
  inConversation: 'in {name}',
  inDirect: 'in a direct chat',
  inDirectWith: 'in a direct chat with {name}',
  reply: 'reply',
  noText: 'A message without text; open it to see it',
  noResultsTitle: 'No matching message',
  noResultsBody:
    'Try other words or loosen the filters. A message sent just now shows up in search after a few seconds.',
  notReadyTitle: 'Search is not ready right now',
  notReadyBody:
    'The search index is being prepared or the search server cannot be reached. Chat is not affected; try again in a moment.',
  rateLimited: 'Too many searches in a short time. Wait a few seconds and try again.',
  refusedTooLong: 'The text is too long: at most {max} characters.',
  refusedTooManyTerms: 'Too many words: a search takes at most {max}.',
  refusedTooManyPeople: 'Too many senders chosen: at most {max} people.',
  refusedBadRange: 'The first day cannot come after the last one.',
  refusedMemberships:
    'You are a member of so many conversations that they cannot be searched all at once. Choose a conversation.',
  refusedConversation: 'The conversation chosen is no longer open to you. Choose another one.',
  refusedFormat: 'The server could not read the search. Change it and try again.',
  failed: 'The search failed. Check your connection and try again.',
  moreFailed: 'The next results could not be loaded.',
  cursorRefused: 'The next results can no longer be read; start the search again.',
  helpIntro:
    'Messages containing every word. Results come day by day, newest first; within a day, messages with the exact word first, then its inflected forms. Typing without Turkish letters works too ("gorusme" finds "görüşme").',
  helpPhrase: '"project plan": the words next to each other, in this order.',
  helpFrom: 'from:ayse or from:"Ayşe Yılmaz": one person’s messages.',
  helpIn: 'in:"Sales team": in one conversation only.',
  helpDates:
    'after:2026-11-01, before:today: a date range (after includes its day, before does not).',
  helpHas:
    'has:file: only messages with files. Files are found by the words of their names too ("report" finds report_2024.xlsx).',
  helpShortcut: 'Ctrl+E opens search from anywhere (Ctrl+Shift+F while typing).',
} satisfies TranslationOf<typeof tr>;
