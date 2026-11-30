import { defineMessages } from '@yanki/i18n';
import type { Translate } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** Texts of the shell (`useT(shellMessages)`). */
export const shellMessages = defineMessages(tr, en);

/** The translate function of these texts. */
export type ShellTranslate = Translate<typeof tr>;
