import { defineMessages } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** Texts of the service worker's notifications (`createTranslator(workerMessages, locale)`). */
export const workerMessages = defineMessages(tr, en);
