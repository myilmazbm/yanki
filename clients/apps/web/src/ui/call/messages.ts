import { defineMessages } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** The call kit's texts (its own catalog: it loads with the call's lazy parts). */
export const callMessages = defineMessages(tr, en);
