import type { HttpResponseLike } from '../auth/http.js';
import { YankiApiError } from '../api/errors.js';
import type { ChatProblemCode } from '../api/errors.js';
import { describePath, segment } from '../api/http.js';
import { BodyError, isRecord } from '../api/parse.js';
import type { StoredAttachment } from '../storage/Storage.js';

/**
 * The client of the upload protocol (docs/protocol.md "Yükleme (T8)"): one call per route, no
 * retry and no state. The resume loop (`transfer.ts`) decides what to call and what an answer
 * means. Error mapping is the core's (`YankiApiError`), with the M4 codes of "Dosya hata kodları
 * (M4)" known; messages carry no identifier and no file name.
 */

/** What `AbortSignal` offers that the upload path reads (every platform's signal has it). */
export interface AbortSignalLike {
  readonly aborted: boolean;
}

/** An `AbortController` as the platform makes it. */
export interface AbortControllerLike {
  readonly signal: AbortSignalLike;
  abort(): void;
}

/**
 * The HTTP seam of the upload entry (docs/m4-plan.md T12): the core's `HttpFetch` with a binary
 * body and an abort signal. The global `fetch` of browsers, WebView2, Node and React Native
 * satisfies it structurally; the web app passes `(url, init) => window.fetch(url, init as
 * RequestInit)`. Used only by `@yanki/core/uploads`.
 */
export type UploadFetch = (url: string, init: UploadRequestInit) => Promise<HttpResponseLike>;

export interface UploadRequestInit {
  method: string;
  headers: Record<string, string>;
  /** JSON text, or a part's bytes. */
  body?: string | Uint8Array<ArrayBuffer>;
  credentials: 'include' | 'omit';
  /** Aborts the request: the fetch rejects and no answer is read. */
  signal?: AbortSignalLike;
}

/** The upload object (docs/protocol.md "Yükleme nesnesi"), as its uploader sees it. */
export interface UploadState {
  id: string;
  conversationId: string;
  mediaType: string;
  size: number;
  /** Bytes of every part but the last (8 MiB); the server's word, never assumed. */
  partBytes: number;
  /** Recorded part numbers (1-based), ascending: the truth about what arrived. */
  receivedParts: number[];
  completed: boolean;
  bound: boolean;
  /** Epoch ms; absent once bound. */
  expiresAt?: number;
  /** The completed file's attachment object (state and `hasPreview` included). */
  attachment?: StoredAttachment;
  /**
   * State read only: the answering node cannot take file bytes now (its file share is out of
   * reach), so a part or the completion would get `503 unavailable`. Absent from an older server.
   */
  unavailable?: boolean;
}

/** The file form of `POST /api/v1/uploads`. */
export interface OpenFileRequest {
  conversationId: string;
  name: string;
  mediaType: string;
  size: number;
  width?: number;
  height?: number;
  placeholder?: string;
}

/** The thumbnail form (`previewOf`, T9). */
export interface OpenThumbnailRequest {
  previewOf: string;
  mediaType: string;
  size: number;
}

export interface UploadApi {
  open(
    request: OpenFileRequest | OpenThumbnailRequest,
    signal?: AbortSignalLike,
  ): Promise<UploadState>;
  /** `PUT …/parts/{n}` with the part's SHA-256 in `Content-Digest` (RFC 9530). */
  putPart(
    uploadId: string,
    part: number,
    bytes: Uint8Array<ArrayBuffer>,
    digest: Uint8Array,
    signal?: AbortSignalLike,
  ): Promise<void>;
  state(uploadId: string, signal?: AbortSignalLike): Promise<UploadState>;
  complete(uploadId: string, signal?: AbortSignalLike): Promise<UploadState>;
  /** `DELETE`: `404` (already gone) is success too. */
  cancel(uploadId: string): Promise<void>;
}

export interface UploadApiOptions {
  /** Origin of the node, e.g. `https://yanki.corp.example`. */
  baseUrl: string;
  fetch: UploadFetch;
  /** Bearer token; an empty one sends no `Authorization` header (cookie sessions). */
  getToken?: () => Promise<string>;
  credentials?: 'include' | 'omit';
}

const PROBLEM_CODES: ReadonlySet<string> = new Set<ChatProblemCode>([
  'unauthenticated',
  'bad_request',
  'forbidden',
  'not_found',
  'conflict',
  'limit_exceeded',
  'rate_limited',
  'unavailable',
  'internal',
  'parts_missing',
  'upload_expired',
  'file_type_blocked',
  'part_digest_mismatch',
]);

const BASE64 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';

/** Standard, padded base64 (no `btoa` in the platform-free lib). */
export function base64(bytes: Uint8Array): string {
  let out = '';
  for (let i = 0; i < bytes.length; i += 3) {
    const n = ((bytes[i] ?? 0) << 16) | ((bytes[i + 1] ?? 0) << 8) | (bytes[i + 2] ?? 0);
    out +=
      (BASE64[(n >> 18) & 63] ?? '') +
      (BASE64[(n >> 12) & 63] ?? '') +
      (i + 1 < bytes.length ? (BASE64[(n >> 6) & 63] ?? '') : '=') +
      (i + 2 < bytes.length ? (BASE64[n & 63] ?? '') : '=');
  }
  return out;
}

function toCount(value: unknown, name: string): number {
  const n = typeof value === 'string' && /^\d+$/.test(value) ? Number(value) : value;
  if (typeof n !== 'number' || !Number.isSafeInteger(n) || n < 0) {
    throw new BodyError(`${name} is not a count`);
  }
  return n;
}

function requireText(body: Record<string, unknown>, name: string): string {
  const value = body[name];
  if (typeof value !== 'string' || value === '') throw new BodyError(`${name} is not a string`);
  return value;
}

/** An attachment object (`yanki.v1.Attachment` JSON) in the stored form. */
export function parseAttachment(raw: unknown): StoredAttachment {
  if (!isRecord(raw)) throw new BodyError('attachment is not an object');
  const attachment: StoredAttachment = {
    id: requireText(raw, 'id').toLowerCase(),
    name: requireText(raw, 'name'),
    mediaType: requireText(raw, 'mediaType'),
    size: toCount(raw.size, 'size'),
  };
  if (raw.width != null && raw.height != null) {
    const width = toCount(raw.width, 'width');
    const height = toCount(raw.height, 'height');
    if (width > 0 && height > 0) {
      attachment.width = width;
      attachment.height = height;
    }
  }
  if (typeof raw.placeholder === 'string' && raw.placeholder !== '')
    attachment.placeholder = raw.placeholder;
  // proto3 JSON writes the enum's name; a number is accepted too, an unknown name reads as scanning.
  const state =
    typeof raw.state === 'number' ? raw.state : ATTACHMENT_STATES.indexOf(String(raw.state));
  if (state > 0) attachment.state = state;
  if (raw.hasPreview === true) attachment.hasPreview = true;
  return attachment;
}

/** `AttachmentState` names by value (proto3 JSON); index 0 (scanning) is omitted on the wire. */
const ATTACHMENT_STATES = [
  'ATTACHMENT_STATE_UNSPECIFIED',
  'ATTACHMENT_STATE_CLEAN',
  'ATTACHMENT_STATE_HARMFUL',
  'ATTACHMENT_STATE_FAILED',
  'ATTACHMENT_STATE_NOT_SCANNED',
];

/** The `{"upload": …}` body of the open, the state read and the complete. */
export function parseUpload(body: unknown): UploadState {
  const raw = isRecord(body) ? body.upload : undefined;
  if (!isRecord(raw)) throw new BodyError('upload is not an object');
  const partBytes = toCount(raw.partBytes, 'partBytes');
  if (partBytes === 0) throw new BodyError('partBytes is not positive');
  if (!Array.isArray(raw.receivedParts)) throw new BodyError('receivedParts is not an array');
  const upload: UploadState = {
    id: requireText(raw, 'id').toLowerCase(),
    conversationId: requireText(raw, 'conversationId').toLowerCase(),
    mediaType: requireText(raw, 'mediaType'),
    size: toCount(raw.size, 'size'),
    partBytes,
    receivedParts: raw.receivedParts.map((n) => toCount(n, 'receivedParts')),
    completed: raw.completed === true,
    bound: raw.bound === true,
  };
  if (typeof raw.expiresAt === 'string') {
    const at = Date.parse(raw.expiresAt);
    if (!Number.isNaN(at)) upload.expiresAt = at;
  }
  if (raw.attachment != null) upload.attachment = parseAttachment(raw.attachment);
  if (raw.unavailable === true) upload.unavailable = true;
  return upload;
}

function toOrigin(baseUrl: string): string {
  const match = /^(https?:\/\/[^/?#]+)/i.exec(baseUrl.trim());
  if (match?.[1] === undefined) throw new TypeError('baseUrl must be an absolute http(s) URL.');
  return match[1];
}

/** Creates the {@link UploadApi} of one node. */
export function createUploadApi(options: UploadApiOptions): UploadApi {
  const origin = toOrigin(options.baseUrl);
  const credentials = options.credentials ?? 'omit';

  async function call(
    method: string,
    path: string,
    ok: number,
    body?: string | Uint8Array<ArrayBuffer>,
    extra: Record<string, string> = {},
    signal?: AbortSignalLike,
  ): Promise<unknown> {
    const headers: Record<string, string> = { Accept: 'application/json', ...extra };
    const token = options.getToken === undefined ? '' : await options.getToken();
    if (token !== '') headers.Authorization = `Bearer ${token}`;
    const init: UploadRequestInit = { method, headers, credentials };
    if (body !== undefined) init.body = body;
    if (signal !== undefined) init.signal = signal;
    const where = `${method} ${describePath(path)}`;
    let response: HttpResponseLike;
    let text: string;
    try {
      response = await options.fetch(origin + path, init);
      text = await response.text();
    } catch (cause) {
      throw new YankiApiError({
        reason: 'transport',
        message: `${where} failed before a response arrived`,
        cause,
      });
    }
    let parsed: unknown;
    try {
      parsed = text === '' ? undefined : (JSON.parse(text) as unknown);
    } catch {
      parsed = undefined;
    }
    if (response.status !== ok) {
      const raw = isRecord(parsed) && typeof parsed.code === 'string' ? parsed.code : undefined;
      if (raw !== undefined && !PROBLEM_CODES.has(raw)) {
        throw new YankiApiError({
          reason: 'protocol',
          status: response.status,
          message: `${where} answered ${response.status.toString()} with an unknown code`,
        });
      }
      const retryAfter =
        isRecord(parsed) && typeof parsed.retryAfterMs === 'number'
          ? parsed.retryAfterMs
          : undefined;
      throw new YankiApiError({
        reason: 'http',
        status: response.status,
        code: raw as ChatProblemCode | undefined,
        retryAfterMs: retryAfter,
        message: `${where} answered ${response.status.toString()}${raw === undefined ? '' : ` (${raw})`}`,
      });
    }
    return parsed;
  }

  async function upload(
    method: string,
    path: string,
    ok: number,
    body?: string,
    signal?: AbortSignalLike,
  ): Promise<UploadState> {
    const extra: Record<string, string> =
      body === undefined ? {} : { 'Content-Type': 'application/json' };
    const answer = await call(method, path, ok, body, extra, signal);
    try {
      return parseUpload(answer);
    } catch (cause) {
      if (!(cause instanceof BodyError)) throw cause;
      throw new YankiApiError({
        reason: 'protocol',
        status: ok,
        message: `${method} ${describePath(path)}: ${cause.message}`,
      });
    }
  }

  const uploadPath = (id: string): string => `/api/v1/uploads/${segment(id)}`;

  return {
    open(request, signal) {
      // `size` is an int64 string on the wire.
      return upload(
        'POST',
        '/api/v1/uploads',
        201,
        JSON.stringify({ ...request, size: request.size.toString() }),
        signal,
      );
    },
    async putPart(uploadId, part, bytes, digest, signal) {
      await call(
        'PUT',
        `${uploadPath(uploadId)}/parts/${part.toString()}`,
        204,
        bytes,
        {
          'Content-Type': 'application/octet-stream',
          'Content-Digest': `sha-256=:${base64(digest)}:`,
        },
        signal,
      );
    },
    state: (uploadId, signal) => upload('GET', uploadPath(uploadId), 200, undefined, signal),
    complete: (uploadId, signal) =>
      upload('POST', `${uploadPath(uploadId)}/complete`, 200, undefined, signal),
    async cancel(uploadId) {
      try {
        await call('DELETE', uploadPath(uploadId), 204);
      } catch (error) {
        if (!(error instanceof YankiApiError && error.status === 404)) throw error;
      }
    },
  };
}
