// Texts of a message's files and of the picture viewer: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  listLabel: 'Attachments',
  scanning: 'Scanning',
  clean: 'Scanned',
  harmful: 'Found harmful; cannot be opened',
  failed: 'Could not be scanned; cannot be opened',
  notScannedBlocked: 'Not scanned; cannot be opened without the administrator’s permission',
  notScannedAllowed: 'Not scanned; open with care',
  notScannedRefused:
    'Not scanned; this server does not allow files that were not scanned to be downloaded',
  tryDownload: 'Try to download',
  tryDownloadFile: 'Try to download {name}',
  tryDownloadFailed: 'Not scanned; the download could not be started, try again',
  tryDownloadChecking: 'Checking',
  notScannedStarted: 'Not scanned; this server allowed the download, open with care',
  tryDownloadSignIn: 'Not scanned; your session has ended, sign in again',
  tryDownloadGone: 'Not scanned; the file can no longer be reached',
  sending: 'Sending',
  fileLabel: '{name}, {size}, {state}',
  download: 'Download',
  downloadFile: 'Download {name}',
  openPicture: 'Open the picture {name}',
  viewerClose: 'Close',
  viewerNext: 'Next picture',
  viewerPrevious: 'Previous picture',
  viewerZoomIn: 'Zoom in',
  viewerZoomOut: 'Zoom out',
  viewerFit: 'Fit to screen',
  viewerPosition: '{index} / {count}',
  viewerLoading: 'Loading the picture',
  viewerFailed: 'The picture cannot be shown. You can download it and open it.',
  viewerHelp:
    'Left and right arrow: previous and next picture; + and −: zoom; 0: fit; Escape: close.',
} satisfies TranslationOf<typeof tr>;
