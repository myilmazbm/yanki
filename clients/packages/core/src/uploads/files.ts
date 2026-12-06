import type { OpenFileRequest } from './protocol.js';

/**
 * The bounds of a file before anything is opened (docs/protocol.md "Dosya mesajı (T10)", "Yükleme
 * (T8)", K7, K12). The UI package makes the thumbnail, the dimensions and the placeholder; this
 * module takes them as inputs and refuses what the contract refuses, so no upload is opened that
 * the server would turn down for its form.
 */

/** Bytes of a file, read a range at a time (a `File`/`Blob` slice on the web). */
export interface UploadSource {
  readonly size: number;
  /** The bytes `start ≤ i < end`; a source that changed or cannot be read rejects. */
  read(start: number, end: number): Promise<Uint8Array<ArrayBuffer>>;
}

/** One file of a selection, as the UI hands it over. */
export interface FileInput {
  source: UploadSource;
  /** The name to show; shortened in the middle when longer than 100 UTF-16 units. */
  name: string;
  /** The type the platform reports; normalized, `application/octet-stream` when unusable. */
  mediaType?: string;
  /** An image's pixel size, orientation applied; both or neither, each 1–65,535. */
  width?: number;
  height?: number;
  /** A blurhash (base83, 1–64 characters). */
  placeholder?: string;
  /** The image's thumbnail (K12, T9): JPEG, PNG or WebP, at most 262,144 bytes. */
  thumbnail?: { source: UploadSource; mediaType: string };
}

/** Why a selection was refused before anything was opened. */
export type FileInputErrorReason =
  | 'feature-level'
  | 'no-files'
  | 'too-many-files'
  | 'empty-file'
  | 'file-too-large'
  | 'invalid-dimensions'
  | 'invalid-placeholder'
  | 'invalid-thumbnail'
  | 'caption-too-long';

/** A selection refused before any upload was opened. `index`: the file at fault, when one is. */
export class FileInputError extends Error {
  override readonly name = 'FileInputError';
  constructor(
    readonly reason: FileInputErrorReason,
    readonly index?: number,
  ) {
    super(`the selection was refused: ${reason}`);
  }
}

/** The most UTF-16 units of a name (T10). */
export const MAX_FILE_NAME_LENGTH = 100;
/**
 * The largest file of M4 whatever the policy (`FileContract.MaxFileBytesCeiling`, T13): 128 MiB.
 * The limit a node announces at connection may be old (an administrator's change reaches a
 * connection only at its next `Welcome`), so the client refuses by itself only above this ceiling
 * and leaves the rest to the server's answer.
 */
export const MAX_FILE_BYTES_CEILING = 134_217_728;
/** The largest thumbnail (T9). */
export const MAX_THUMBNAIL_BYTES = 262_144;
const THUMBNAIL_TYPES: ReadonlySet<string> = new Set(['image/jpeg', 'image/png', 'image/webp']);
const MEDIA_TYPE = /^[a-z0-9][a-z0-9!#$&^_.+-]*\/[a-z0-9][a-z0-9!#$&^_.+-]*$/;
const BLURHASH = /^[0-9A-Za-z#$%*+,\-.:;=?@[\]^_{|}~]{1,64}$/;
const ELLIPSIS = '…';

/** A lone surrogate or a control character (Cc) becomes `_`; the name is then well-formed. */
function cleanName(name: string): string {
  return name.replace(
    // eslint-disable-next-line no-control-regex -- the contract refuses control characters (Cc)
    /[\u0000-\u001f\u007f-\u009f]|[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/g,
    '_',
  );
}

/** The first `units` UTF-16 units of `text`, without cutting a surrogate pair. */
function headOf(text: string, units: number): string {
  const code = text.charCodeAt(units - 1);
  return text.slice(0, code >= 0xd800 && code <= 0xdbff ? units - 1 : units);
}

/** The last `units` UTF-16 units of `text`, without cutting a surrogate pair. */
function tailOf(text: string, units: number): string {
  if (units <= 0) return '';
  const start = text.length - units;
  const code = text.charCodeAt(start);
  return text.slice(code >= 0xdc00 && code <= 0xdfff ? start + 1 : start);
}

/**
 * The name as the contract takes it (T10): control characters and lone surrogates replaced,
 * `file` when nothing is left, and a name longer than 100 UTF-16 units shortened in the middle with
 * `…`, keeping its extension (the part after the last dot, when that is at most 20 units).
 */
export function shortenFileName(name: string): string {
  const clean = cleanName(name.trim());
  if (clean === '') return 'file';
  if (clean.length <= MAX_FILE_NAME_LENGTH) return clean;
  const dot = clean.lastIndexOf('.');
  const extension = dot > 0 && clean.length - dot <= 21 ? clean.slice(dot) : '';
  const room = MAX_FILE_NAME_LENGTH - ELLIPSIS.length - extension.length;
  const stem = clean.slice(0, clean.length - extension.length);
  const front = Math.ceil(room * 0.6);
  return headOf(stem, front) + ELLIPSIS + tailOf(stem, room - front) + extension;
}

/** The media type as the contract takes it: lower case, no parameters; unusable → octet-stream. */
export function normalizeMediaType(mediaType: string | undefined): string {
  const bare = (mediaType ?? '').split(';')[0]?.trim().toLowerCase() ?? '';
  return bare.length <= 100 && MEDIA_TYPE.test(bare) ? bare : 'application/octet-stream';
}

function isDimension(value: number): boolean {
  return Number.isInteger(value) && value >= 1 && value <= 65_535;
}

/**
 * The open request of one file, or a {@link FileInputError}: the size within `1 …` the ceiling
 * ({@link MAX_FILE_BYTES_CEILING}; the node's own limit is its answer's to tell), the dimensions both or neither and in range, the placeholder of the blurhash alphabet, the
 * thumbnail of an allowed type and size.
 */
export function fileRequest(
  conversationId: string,
  file: FileInput,
  index: number,
): OpenFileRequest {
  const size = file.source.size;
  if (size < 1) throw new FileInputError('empty-file', index);
  if (size > MAX_FILE_BYTES_CEILING) throw new FileInputError('file-too-large', index);
  const request: OpenFileRequest = {
    conversationId,
    name: shortenFileName(file.name),
    mediaType: normalizeMediaType(file.mediaType),
    size,
  };
  if (file.width !== undefined || file.height !== undefined) {
    const { width, height } = file;
    if (width === undefined || height === undefined || !isDimension(width) || !isDimension(height))
      throw new FileInputError('invalid-dimensions', index);
    request.width = width;
    request.height = height;
  }
  if (file.placeholder !== undefined) {
    if (!BLURHASH.test(file.placeholder)) throw new FileInputError('invalid-placeholder', index);
    request.placeholder = file.placeholder;
  }
  const thumbnail = file.thumbnail;
  if (
    thumbnail !== undefined &&
    (!THUMBNAIL_TYPES.has(thumbnail.mediaType) ||
      thumbnail.source.size < 1 ||
      thumbnail.source.size > MAX_THUMBNAIL_BYTES)
  ) {
    throw new FileInputError('invalid-thumbnail', index);
  }
  return request;
}
