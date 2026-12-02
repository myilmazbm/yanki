import { defineMessages } from '@yanki/i18n';
import type { Translate } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** Texts of finding people, starting a conversation and a group's details (`useT(peopleMessages)`). */
export const peopleMessages = defineMessages(tr, en);

/** The translate function of these texts. */
export type PeopleTranslate = Translate<typeof tr>;
