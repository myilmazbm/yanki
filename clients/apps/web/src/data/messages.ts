import { defineMessages } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** Texts of the chat data layer (`useT(dataMessages)`, `createTranslator(dataMessages, locale)`). */
export const dataMessages = defineMessages(tr, en);
