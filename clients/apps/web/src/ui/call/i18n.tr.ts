// Texts of the call kit (calls and meetings): the source catalog (Turkish). Its own catalog, not
// the kit's: the kit's is in the first load, these load with the call's lazy parts.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  // Devices.
  deviceMicrophone: 'Mikrofon',
  deviceSpeaker: 'Hoparlör',
  deviceCamera: 'Kamera',
  deviceUnnamedMicrophone: 'Mikrofon {number}',
  deviceUnnamedSpeaker: 'Hoparlör {number}',
  deviceUnnamedCamera: 'Kamera {number}',
  deviceChoose: 'Seçin',
  deviceNoneMicrophone: 'Mikrofon bulunamadı.',
  deviceNoneSpeaker: 'Hoparlör bulunamadı.',
  deviceNoneCamera: 'Kamera bulunamadı.',
  deviceBlockedMicrophone: 'Mikrofon izni verilmedi.',
  deviceBlockedSpeaker: 'Hoparlörleri listeleme izni verilmedi.',
  deviceBlockedCamera: 'Kamera izni verilmedi.',

  // The incoming-call box.
  incomingRegion: 'Gelen aramalar',
  incomingAudio: 'Sesli arama',
  incomingVideo: 'Görüntülü arama',
  announceAudio: '{name} sesli arıyor. Yanıtlamak için {key}.',
  announceVideo: '{name} görüntülü arıyor. Yanıtlamak için {key}.',
  announceGroupAudio: '{conversation}: {name} sesli arıyor. Yanıtlamak için {key}.',
  announceGroupVideo: '{conversation}: {name} görüntülü arıyor. Yanıtlamak için {key}.',
  announceQuiet: 'Başka bir arama.',
  // A call of no stated kind (the M5 contract's calls have none).
  incomingCall: 'Gelen arama',
  announceCall: '{name} arıyor. Yanıtlamak için {key}.',
  announceGroupCall: '{conversation}: {name} arıyor. Yanıtlamak için {key}.',
  answer: 'Yanıtla',
  answerWithoutVideo: 'Görüntüsüz yanıtla',
  decline: 'Reddet',
  connecting: 'Bağlanıyor',
  remaining: '{seconds} sn',
  shortcutKey: 'Ctrl+Shift+Boşluk',
  shortcutHint: '{key}: arama kutusuna git',

  // Call bar.
  microphone: 'Mikrofon',
  camera: 'Kamera',
  screenShare: 'Ekran paylaşımı',
  toggleOn: 'açık',
  toggleOff: 'kapalı',
  toggleState: '{label}: {state}',
  withShortcut: '{text} ({key})',
  opening: 'Açılıyor',
  leave: 'Ayrıl',
  endForEveryone: 'Herkes için bitir',
  more: 'Diğer işlemler',

  // Video tile.
  you: '{name} (siz)',
  screenOf: 'Ekran: {name}',
  mutedMark: 'mikrofonu kapalı',
  pinnedMark: 'sabitlendi',
  qualityPoor: 'bağlantı zayıf',
  qualityLost: 'bağlantı koptu',

  // Grid.
  participants: 'Katılımcılar',
  previousPage: 'Önceki sayfa',
  nextPage: 'Sonraki sayfa',
  pageOf: 'Sayfa {page} / {pages}',

  // Call-in-progress strip.
  callInProgress: 'Arama sürüyor',
  meetingInProgress: 'Toplantı sürüyor',
  people: { other: '{count} kişi' },
  moreCount: '+{count}',
  join: 'Katıl',
  returnToCall: 'Aramaya dön',
});
