import { defineMessages } from '@yanki/i18n';
import type { Translate } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** Texts of the sign-in screens (`useT(authMessages)`). */
export const authMessages = defineMessages(tr, en);

/** The translate function of these texts. */
export type AuthTranslate = Translate<typeof tr>;
