import { defineMessages } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** Texts shared by every place that turns a message into words (`useT(textMessages)`). */
export const textMessages = defineMessages(tr, en);
