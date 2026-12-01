import { defineMessages } from '@yanki/i18n';
import type { Translate } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** Texts of the teams and channels screens (`useT(teamsMessages)`). */
export const teamsMessages = defineMessages(tr, en);

/** The translate function of these texts. */
export type TeamsTranslate = Translate<typeof tr>;
