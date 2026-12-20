// Texts of the meeting views and the meeting link (m5-web-meeting): the source catalog (Turkish).
// Loaded with the meeting's lazy chunk.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  // The views.
  layoutGrid: 'Izgara görünümü',
  layoutSpeaker: 'Konuşmacı görünümü',
  pin: 'Sabitle',
  unpin: 'Sabitlemeyi kaldır',
  tileActions: '{name}: eylemler',
  people: 'Katılımcılar',
  peopleCount: { one: 'Katılımcılar ({count})', other: 'Katılımcılar ({count})' },
  closePeople: 'Katılımcıları kapat',
  roleHost: 'toplantı sahibi',
  roleCohost: 'ortak sahip',
  roleViewer: 'izleyici',
  micOffMark: 'mikrofon kapalı',
  sharingMark: 'ekran paylaşıyor',
  connectingMark: 'bağlanıyor',
  you: '{name} (siz)',

  // Screen sharing.
  shareStart: 'Ekranı paylaş',
  shareStop: 'Paylaşımı durdur',
  sharingMonitor: 'Ekranınızın tamamını paylaşıyorsunuz.',
  sharingWindow: 'Bir pencereyi paylaşıyorsunuz.',
  sharingBrowser: 'Bir sekmeyi paylaşıyorsunuz.',
  sharingOther: 'Ekranınızı paylaşıyorsunuz.',
  shareBusyOther: '{name} ekranını paylaşıyor. Aynı anda tek ekran paylaşılır.',
  shareFailed: 'Ekran paylaşılamadı. Yeniden deneyin.',
  shareTakenOver: '{name} sizinle aynı anda paylaşmaya başladı; sizin paylaşımınız durdu.',
  shareEnded: 'Ekran paylaşımı bitti.',

  // The host's controls.
  mute: 'Sessize al (kişi mikrofonunu kendisi yeniden açabilir)',
  remove: 'Toplantıdan çıkar',
  makeCohost: 'Ortak sahip yap',
  unmakeCohost: 'Ortak sahipliği geri al',
  unmakeCohostWebinar: 'Ortak sahipliği geri al (izleyici olur)',
  removeTitle: '{name} toplantıdan çıkarılsın mı?',
  removeBody: 'Bu toplantıya yeniden katılamaz.',
  removeConfirm: 'Çıkar',
  removeCancel: 'Vazgeç',
  mutedDone: '{name} sessize alındı.',
  removedDone: '{name} toplantıdan çıkarıldı.',
  cohostDone: '{name} artık ortak sahip.',
  cohostUndone: '{name} artık ortak sahip değil.',
  hostMediaDown:
    'Medya sunucusu yanıt vermedi; {name} sessize alınamadı. Biraz sonra yeniden deneyin.',
  hostForbidden: 'Bu denetim artık sizin değil; katılımcılar yenilendi.',
  hostGone: '{name} artık toplantıda değil.',
  hostBusy: 'Çok fazla deneme. Biraz bekleyip yeniden deneyin.',
  hostFailed: 'Olmadı. Yeniden deneyin.',
  madeCohost:
    'Artık ortak sahipsiniz: katılımcıları sessize alabilir ve toplantıdan çıkarabilirsiniz.',
  unmadeCohost: 'Artık ortak sahip değilsiniz.',

  // The webinar.
  promoted: 'Artık konuşabilirsiniz: hazır olduğunuzda mikrofonunuzu ya da kameranızı açın.',
  demoted: 'Artık izliyorsunuz. Bir toplantı sahibi size yeniden söz verebilir.',

  // A meeting's link.
  copyLink: 'Toplantı bağlantısını kopyala',
  linkCopied: 'Bağlantı kopyalandı.',
  linkCopyFailed: 'Bağlantı kopyalanamadı. Tarayıcı panoya izin vermiyor.',
});
