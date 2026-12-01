// The app's own texts, in the person's language: flows find elements by role and the accessible
// name the app gives them, so a reworded label changes the catalog and the flow follows.
import { createTranslator } from '@yanki/i18n';
import type { Locale } from '@yanki/i18n';
import { brand } from '@yanki/tokens';
import { dataMessages } from '../../src/data/messages.ts';
import { adminMessages } from '../../src/admin/messages.ts';
import { activityMessages } from '../../src/features/activity/messages.ts';
import { reactionMessages } from '../../src/features/reactions/messages.ts';
import { reactionPickerMessages } from '../../src/features/reactions/picker/messages.ts';
import { threadMessages } from '../../src/features/threads/messages.ts';
import { threadPanelMessages } from '../../src/features/threads/panel/messages.ts';
import { authMessages } from '../../src/features/auth/messages.ts';
import { composerMessages } from '../../src/features/composer/messages.ts';
import { peopleMessages } from '../../src/features/people/messages.ts';
import { searchMessages } from '../../src/features/search/messages.ts';
import { settingsMessages } from '../../src/features/settings/messages.ts';
import { sidebarMessages } from '../../src/features/sidebar/messages.ts';
import { teamsMessages } from '../../src/features/teams/messages.ts';
import { timelineActionMessages } from '../../src/features/timeline/actions/messages.ts';
import { timelineMessages } from '../../src/features/timeline/messages.ts';
import { shellMessages } from '../../src/shell/messages.ts';

export const product = { product: brand.name };

export function texts(locale: Locale) {
  return {
    actions: createTranslator(timelineActionMessages, locale),
    activity: createTranslator(activityMessages, locale),
    admin: createTranslator(adminMessages, locale),
    auth: createTranslator(authMessages, locale),
    composer: createTranslator(composerMessages, locale),
    data: createTranslator(dataMessages, locale),
    people: createTranslator(peopleMessages, locale),
    reactions: createTranslator(reactionMessages, locale),
    reactionPicker: createTranslator(reactionPickerMessages, locale),
    search: createTranslator(searchMessages, locale),
    settings: createTranslator(settingsMessages, locale),
    shell: createTranslator(shellMessages, locale),
    sidebar: createTranslator(sidebarMessages, locale),
    teams: createTranslator(teamsMessages, locale),
    threads: createTranslator(threadMessages, locale),
    threadPanel: createTranslator(threadPanelMessages, locale),
    timeline: createTranslator(timelineMessages, locale),
  };
}

export type Texts = ReturnType<typeof texts>;

/**
 * Turkish texts of the app that differ from their English translation, cut at placeholders and
 * kept when a piece is long enough to be a phrase: none of them may show on an English screen.
 */
export function turkishOnlyPhrases(): string[] {
  const bundles = [
    activityMessages,
    adminMessages,
    authMessages,
    composerMessages,
    dataMessages,
    peopleMessages,
    reactionMessages,
    reactionPickerMessages,
    searchMessages,
    settingsMessages,
    shellMessages,
    sidebarMessages,
    teamsMessages,
    threadMessages,
    threadPanelMessages,
    timelineActionMessages,
    timelineMessages,
  ];
  const phrases = new Set<string>();
  const add = (tr: unknown, en: unknown) => {
    if (typeof tr === 'string') {
      if (tr === en) return;
      for (const piece of tr.split(/\{\w+\}/)) {
        const phrase = piece.trim();
        if (phrase.length >= 8) phrases.add(phrase);
      }
    } else if (typeof tr === 'object' && tr !== null) {
      for (const [key, value] of Object.entries(tr))
        add(value, (en as Record<string, unknown>)[key]);
    }
  };
  for (const bundle of bundles)
    for (const [key, value] of Object.entries(bundle.tr))
      add(value, (bundle.en as Record<string, unknown>)[key]);
  return [...phrases];
}
