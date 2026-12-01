import { defineMessages } from '@yanki/i18n';
import type { Translate } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** Texts of message search (`useT(searchMessages)`). */
export const searchMessages = defineMessages(tr, en);

/** The translate function of these texts. */
export type SearchTranslate = Translate<typeof tr>;
