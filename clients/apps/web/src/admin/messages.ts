import { defineMessages } from '@yanki/i18n';
import type { Translate } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** Texts of the admin panel (`useT(adminMessages)`). */
export const adminMessages = defineMessages(tr, en);

/** The translate function of these texts. */
export type AdminTranslate = Translate<typeof tr>;
