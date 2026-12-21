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
import { callsMessages } from '../../src/features/calls/messages.ts';
import { roomMessages } from '../../src/features/calls/room/messages.ts';
import { callMessages } from '../../src/ui/call/messages.ts';
import { composerMessages } from '../../src/features/composer/messages.ts';
import { composerPartMessages } from '../../src/features/composer/picker/messages.ts';
import { runtimeMessages } from '../../src/files/runtime/messages.ts';
import { viewMessages } from '../../src/files/view/messages.ts';
import { peopleMessages } from '../../src/features/people/messages.ts';
import { searchMessages } from '../../src/features/search/messages.ts';
import { settingsMessages } from '../../src/features/settings/messages.ts';
import { settingsPageMessages } from '../../src/features/settings/page/messages.ts';
import { jumpMessages } from '../../src/features/sidebar/jump/messages.ts';
import { sidebarMessages } from '../../src/features/sidebar/messages.ts';
import { teamsMessages } from '../../src/features/teams/messages.ts';
import { timelineActionMessages } from '../../src/features/timeline/actions/messages.ts';
import { timelineMessages } from '../../src/features/timeline/messages.ts';
import { shellMessages } from '../../src/shell/messages.ts';
import { textMessages } from '../../src/text/messages.ts';

export const product = { product: brand.name };

export function texts(locale: Locale) {
  return {
    actions: createTranslator(timelineActionMessages, locale),
    activity: createTranslator(activityMessages, locale),
    admin: createTranslator(adminMessages, locale),
    auth: createTranslator(authMessages, locale),
    calls: createTranslator(callsMessages, locale),
    callKit: createTranslator(callMessages, locale),
    callRoom: createTranslator(roomMessages, locale),
    composer: createTranslator(composerMessages, locale),
    composerParts: createTranslator(composerPartMessages, locale),
    data: createTranslator(dataMessages, locale),
    files: createTranslator(runtimeMessages, locale),
    fileView: createTranslator(viewMessages, locale),
    jump: createTranslator(jumpMessages, locale),
    people: createTranslator(peopleMessages, locale),
    reactions: createTranslator(reactionMessages, locale),
    reactionPicker: createTranslator(reactionPickerMessages, locale),
    search: createTranslator(searchMessages, locale),
    settings: createTranslator(settingsMessages, locale),
    settingsPage: createTranslator(settingsPageMessages, locale),
    shell: createTranslator(shellMessages, locale),
    sidebar: createTranslator(sidebarMessages, locale),
    teams: createTranslator(teamsMessages, locale),
    text: createTranslator(textMessages, locale),
    threads: createTranslator(threadMessages, locale),
    threadPanel: createTranslator(threadPanelMessages, locale),
    timeline: createTranslator(timelineMessages, locale),
  };
}

export type Texts = ReturnType<typeof texts>;

/** A catalogue as `defineMessages` makes it: the Turkish source and its English translation. */
export interface PhraseBundle {
  readonly tr: object;
  readonly en: object;
}

/**
 * Turkish texts of the app that differ from their English translation, cut at placeholders and
 * kept when a piece is long enough to be a phrase: none of them may show on an English screen.
 * `extra` adds catalogues of the screens a flow checks beyond the shared ones (the calls' and the
 * meetings', calls-keyboard.flow.ts).
 */
export function turkishOnlyPhrases(extra: readonly PhraseBundle[] = []): string[] {
  const bundles: PhraseBundle[] = [
    ...extra,
    activityMessages,
    adminMessages,
    authMessages,
    composerMessages,
    composerPartMessages,
    dataMessages,
    peopleMessages,
    reactionMessages,
    reactionPickerMessages,
    searchMessages,
    settingsMessages,
    settingsPageMessages,
    runtimeMessages,
    viewMessages,
    shellMessages,
    sidebarMessages,
    jumpMessages,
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
