/**
 * `@yanki/core/uploads` — the upload module (docs/m4-plan.md T12): a separate entry, loaded lazily
 * by the app when the user first attaches a file, measured on its own budget. Nothing of it is part
 * of `createChatClient` or of the web app's first load.
 *
 * @see docs/client-core.md "Dosyalar (M4)"
 * @see docs/protocol.md "Yükleme (T8)"
 */
export { createFileSender, UPLOADS_KEY } from './sender.js';
export type {
  FileSender,
  FileSenderEvents,
  FileSelectOptions,
  FileSenderOptions,
  FileSetExtras,
  FileSetView,
  FileState,
  FileView,
  InterruptedSet,
  NotQueuedReason,
} from './sender.js';
export {
  FileInputError,
  MAX_FILE_BYTES_CEILING,
  MAX_FILE_NAME_LENGTH,
  MAX_THUMBNAIL_BYTES,
  normalizeMediaType,
  shortenFileName,
} from './files.js';
export type { FileInput, FileInputErrorReason, UploadSource } from './files.js';
export { base64, createUploadApi, parseAttachment, parseUpload } from './protocol.js';
export type {
  AbortControllerLike,
  AbortSignalLike,
  OpenFileRequest,
  OpenThumbnailRequest,
  UploadApi,
  UploadApiOptions,
  UploadFetch,
  UploadRequestInit,
  UploadState,
} from './protocol.js';
export { Transfer, TransferError, webCryptoSha256 } from './transfer.js';
export type { Sha256, TransferFailure, TransferOptions } from './transfer.js';
