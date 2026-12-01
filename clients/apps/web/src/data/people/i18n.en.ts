// Texts of the shared people picker: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  hint: 'Type the start of a name or user name.',
  results: 'People found',
  searching: 'Searching…',
  resultCount: {
    '=0': 'Nobody found.',
    one: '{count} person found.',
    other: '{count} people found.',
  },
  failed: 'People search failed. Try again in a moment.',
  rateLimited: 'Searched too often. Wait a moment and try again.',
  unavailable: 'People search becomes available once the server is updated.',
  selected: 'Selected people',
  remove: 'Remove {name} from the selection',
  added: '{name} selected.',
  removed: '{name} removed from the selection.',
  inactive: 'inactive',
} satisfies TranslationOf<typeof tr>;
