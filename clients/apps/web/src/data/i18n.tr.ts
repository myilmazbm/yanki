// Texts of the chat data layer (local data, the single active tab, names): the source catalog.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  storageFailed:
    'Bu tarayıcıda yerel veriler açılamadı. Tarayıcının site verisi ayarlarını denetleyip yeniden deneyin.',
  storageBlocked:
    '{product} başka bir sekmede açık olduğu için yerel veriler açılamıyor. Öteki {product} sekmelerini kapatıp yeniden deneyin.',
  cleanupBlocked:
    'Önceki oturumdan kalan yerel veriler silinemedi, çünkü {product} başka bir sekmede açık. Öteki {product} sekmelerini kapatıp yeniden deneyin.',
  cleanupFailed:
    'Önceki oturumdan kalan yerel veriler bu tarayıcıda silinemedi. Yeniden deneyin; sorun sürerse tarayıcının site verilerini temizleyin.',
  takeoverWaiting: 'Öteki sekme yanıt vermiyor. O sekmeyi kapatın; {product} burada açılacak.',
  takeoverFailed: '{product} bu sekmede açılamadı. Yeniden deneyin.',
  callElsewhereTitle: 'Öteki sekmede bir arama sürüyor',
  callElsewhereBody:
    '{product} burada açılırsa öteki sekme aramadan ayrılır. Arama sürerken {product} öteki sekmede kalabilir.',
  callElsewhereStay: 'Vazgeç',
  callElsewhereTake: 'Aramadan ayrıl ve burada aç',
  pendingTitle: 'Gönderilmemiş işlemler var',
  pendingBody:
    'Bazı mesajlarınız ya da değişiklikleriniz henüz sunucuya ulaşmadı. Oturumu şimdi kapatırsanız bunlar bu tarayıcıdan silinir ve gönderilmez.',
  pendingSignOut: 'Yine de oturumu kapat',
  pendingStay: 'Vazgeç',
  userPending: 'Ad yükleniyor',
  untitledGroup: 'Adsız grup',
  generalChannel: 'Genel',
  userUnknown: 'Bilinmeyen kullanıcı',
  outdated:
    '{product} bu tarayıcıda başka bir sekmede yeni bir sürüme geçti; bu sekme eski kaldı ve buradan mesaj gönderilemez. Yazdığınız bir şey varsa kopyalayın, sonra sayfayı yeniden yükleyin.',
  outdatedTitle: 'Bu sekme eski kaldı',
  outdatedTab:
    '{product} bu tarayıcıda yeni bir sürüme geçti; bu sekme eski kaldı. Burada kullanmak için sayfayı yeniden yükleyin.',
  reload: 'Sayfayı yeniden yükle',
});
