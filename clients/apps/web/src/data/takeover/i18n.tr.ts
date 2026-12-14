// Texts of the take-over question (a lazy part of the data layer's gate): the source catalog.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  callElsewhereTitle: 'Öteki sekmede bir arama sürüyor',
  callElsewhereBody:
    '{product} burada açılırsa öteki sekme aramadan ayrılır. Arama sürerken {product} öteki sekmede kalabilir.',
  callElsewhereStay: 'Vazgeç',
  callElsewhereTake: 'Aramadan ayrıl ve burada aç',
});
