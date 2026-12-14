// Texts of the take-over question: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  callElsewhereTitle: 'A call is running in the other tab',
  callElsewhereBody:
    'If {product} opens here, the other tab leaves the call. {product} can stay in the other tab while the call runs.',
  callElsewhereStay: 'Cancel',
  callElsewhereTake: 'Leave the call and open here',
} satisfies TranslationOf<typeof tr>;
