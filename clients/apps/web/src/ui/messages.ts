import { defineMessages } from '@yanki/i18n';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

/** The kit's own texts; each feature binds its `i18n.{tr,en}.ts` the same way. */
export const uiMessages = defineMessages(tr, en);
