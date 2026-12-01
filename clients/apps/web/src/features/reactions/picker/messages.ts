import { defineMessages } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** Texts of the reaction picker and of who reacted (`useT(reactionPickerMessages)`): only the parts loaded on first use import them, out of the first load. */
export const reactionPickerMessages = defineMessages(tr, en);
