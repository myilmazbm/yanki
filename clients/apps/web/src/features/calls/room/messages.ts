import { defineMessages } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** Texts of the call window (`useT(roomMessages)`); loaded with the window's chunk. */
export const roomMessages = defineMessages(tr, en);
