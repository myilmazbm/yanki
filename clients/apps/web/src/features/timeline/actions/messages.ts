import { defineMessages } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/**
 * Texts of a message's actions, its delete dialog and its refused-change note
 * (`useT(timelineActionMessages)`): only the modules loaded on first use import them, so they stay
 * out of the first load.
 */
export const timelineActionMessages = defineMessages(tr, en);
