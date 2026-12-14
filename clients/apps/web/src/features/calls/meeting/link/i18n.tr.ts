// Texts of a meeting's link and of creating a meeting (m5-web-meeting): the source catalog
// (Turkish). Loaded with the link's lazy chunk.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  // Opening a link; creating a meeting.
  linkTitle: 'Toplantı bağlantısı',
  linkJoining: 'Toplantıya katılınıyor…',
  linkInCall: 'Bir aramadasınız. Ondan ayrılıp bu toplantıya katılmak ister misiniz?',
  linkJoin: 'Ayrıl ve katıl',
  linkCancel: 'Vazgeç',
  linkClose: 'Kapat',
  linkNotFound: 'Bu toplantı bağlantısı geçersiz ya da toplantı artık yok.',
  linkEnded: 'Bu toplantı bitti.',
  linkRemoved: 'Toplantı sahibi sizi bu toplantıdan çıkardı; yeniden katılamazsınız.',
  linkFull: 'Toplantı dolu. Biraz sonra yeniden deneyebilirsiniz.',
  linkMedia: 'Toplantılar şu an kullanılamıyor. Mesajlaşma çalışmaya devam ediyor.',
  linkUnavailable: 'Bu sunucuda toplantı yapılamıyor.',
  linkBusy: 'Çok fazla deneme. Biraz bekleyip yeniden deneyin.',
  linkNetwork: 'Sunucuya ulaşılamadı. Bağlantınızı denetleyip yeniden deneyin.',
  linkFailed: 'Toplantıya katılınamadı. Yeniden deneyin.',
  linkRetry: 'Yeniden dene',
  createTitle: 'Yeni toplantı',
  createName: 'Başlık (isteğe bağlı)',
  createWebinar: 'Webinar: yalnız toplantı sahipleri konuşur, ötekiler izler',
  createStart: 'Toplantıyı başlat',
  createFailed: 'Toplantı başlatılamadı. Yeniden deneyin.',
  createNameTooLong: 'Başlık en çok {max} karakter olabilir.',
  createInCall: 'Bir aramadasınız. Ondan ayrılıp bu toplantıyı başlatmak ister misiniz?',
  createLeaveStart: 'Ayrıl ve başlat',
  createTitleRefused: 'Sunucu bu başlığı kabul etmedi. Daha kısa bir başlık deneyin.',
});
