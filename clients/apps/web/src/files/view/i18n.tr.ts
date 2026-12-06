// Texts of a message's files and of the picture viewer (lazy parts): the source catalog.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  listLabel: 'Ekler',
  scanning: 'Taranıyor',
  clean: 'Tarandı',
  harmful: 'Zararlı bulundu; açılamaz',
  failed: 'Taranamadı; açılamaz',
  notScannedBlocked: 'Taranmadı; yönetici izin vermediği için açılamaz',
  notScannedAllowed: 'Taranmadı; dikkatle açın',
  notScannedRefused: 'Taranmadı; bu sunucu taranmamış dosyaların indirilmesine izin vermiyor',
  tryDownload: 'İndirmeyi dene',
  tryDownloadFile: '{name} dosyasını indirmeyi dene',
  tryDownloadFailed: 'Taranmadı; indirme başlatılamadı, yeniden deneyin',
  sending: 'Gönderiliyor',
  fileLabel: '{name}, {size}, {state}',
  download: 'İndir',
  downloadFile: '{name} dosyasını indir',
  openPicture: '{name} görselini aç',
  viewerClose: 'Kapat',
  viewerNext: 'Sonraki görsel',
  viewerPrevious: 'Önceki görsel',
  viewerZoomIn: 'Yakınlaştır',
  viewerZoomOut: 'Uzaklaştır',
  viewerFit: 'Ekrana sığdır',
  viewerPosition: '{index} / {count}',
  viewerLoading: 'Görsel yükleniyor',
  viewerFailed: 'Görsel gösterilemedi. İndirip açabilirsiniz.',
  viewerHelp:
    'Sol ve sağ ok: önceki ve sonraki görsel; + ve −: yakınlaştır; 0: sığdır; Escape: kapat.',
});
