import { YankiApiError } from '@yanki/core';
import type { Page, PageQuery } from '@yanki/core';
import type { AppServices } from '../platform/services.tsx';

/**
 * The admin panel's three file routes (docs/protocol.md "Dosya yönetimi (M4)"). The core's
 * `AdminApi` does not carry them (its signatures are frozen for M4), so the panel calls them here,
 * on the app's origin with the cookie session, and fails with the same `YankiApiError` the core
 * raises, so `adminProblem` words it. The shapes mirror the frozen OpenAPI document
 * (`FilePolicyDto`, `AdminFileDto`, `AdminFilesResponse`).
 */

/** `GET`/`PUT /api/v1/admin/files/policy`. `maxFileBytes` is an int64 decimal string. */
export interface FilePolicy {
  readonly maxFileBytes: string;
  readonly blockedExtensions: readonly string[];
  readonly unscannedDownloadAllowed: boolean;
}

/** The lists' states (the wire's `state` query). */
export type AdminFileState = 'harmful' | 'failed' | 'not-scanned';

/** One file of a list: never its name or content (K11 (a)). */
export interface AdminFile {
  readonly id: string;
  readonly conversationId: string;
  readonly uploaderId: string;
  readonly mediaType: string;
  /** Bytes, an int64 decimal string. */
  readonly size: string;
  readonly state: string;
  /** When the upload completed (RFC 3339). */
  readonly createdAt: string;
  readonly sha256?: string;
  /** Absent: no message carries the file. */
  readonly messageId?: string;
  /** When the state was written. */
  readonly scannedAt?: string;
  /** The content is gone from the share (a harmful file's). */
  readonly contentDeleted?: boolean;
}

export interface FilesApi {
  policy(): Promise<FilePolicy>;
  setPolicy(policy: FilePolicy): Promise<FilePolicy>;
  files(state: AdminFileState, page?: PageQuery): Promise<Page<AdminFile>>;
}

/** The ceiling of `maxFileBytes` in M4 (`FileContract.MaxFileBytesCeiling`, T13): 128 MiB. */
export const MAX_FILE_BYTES_CEILING = 128 * 1024 * 1024;

/** Most entries of the block list. */
export const MAX_BLOCKED_EXTENSIONS = 200;

/**
 * The product's default block list (`FileContract.DefaultBlockedExtensions`, K7): what applies
 * while no administrator has written a policy. A copy of the server's constant (no route returns
 * it); the policy read answers it as long as no row exists.
 */
export const DEFAULT_BLOCKED_EXTENSIONS: readonly string[] = [
  'appref-ms',
  'appx',
  'bat',
  'chm',
  'cmd',
  'com',
  'cpl',
  'dll',
  'exe',
  'gadget',
  'hta',
  'inf',
  'jar',
  'js',
  'jse',
  'lnk',
  'msi',
  'msix',
  'msp',
  'pif',
  'ps1',
  'psd1',
  'psm1',
  'reg',
  'scr',
  'settingcontent-ms',
  'sys',
  'vbe',
  'vbs',
  'wsf',
  'wsh',
];

/** One block-list entry (`FileContract.IsValidBlockedExtension`): lower case, no dot. */
export function isValidExtension(text: string): boolean {
  return /^[a-z\d][a-z\d_-]{0,31}$/.test(text);
}

function protocolError(what: string): YankiApiError {
  return new YankiApiError({ reason: 'protocol', message: `admin files: ${what}` });
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function parsePolicy(body: unknown): FilePolicy {
  if (
    !isRecord(body) ||
    typeof body.maxFileBytes !== 'string' ||
    !/^\d{1,19}$/.test(body.maxFileBytes) ||
    !Array.isArray(body.blockedExtensions) ||
    !body.blockedExtensions.every((item) => typeof item === 'string') ||
    typeof body.unscannedDownloadAllowed !== 'boolean'
  )
    throw protocolError('the policy is not a policy');
  return {
    maxFileBytes: body.maxFileBytes,
    blockedExtensions: body.blockedExtensions,
    unscannedDownloadAllowed: body.unscannedDownloadAllowed,
  };
}

function parseFiles(body: unknown): Page<AdminFile> {
  if (!isRecord(body) || !Array.isArray(body.files)) throw protocolError('the list is not a list');
  const items = body.files.map((item) => {
    if (!isRecord(item) || typeof item.id !== 'string') throw protocolError('a file is not a file');
    return item as unknown as AdminFile;
  });
  return typeof body.nextCursor === 'string' ? { items, nextCursor: body.nextCursor } : { items };
}

export function createFilesApi(services: AppServices): FilesApi {
  async function call(method: string, path: string, payload?: unknown): Promise<unknown> {
    const headers: Record<string, string> = { Accept: 'application/json' };
    const token = await services.auth.getToken();
    if (token !== '') headers.Authorization = `Bearer ${token}`;
    if (payload !== undefined) headers['Content-Type'] = 'application/json';
    let response;
    try {
      response = await services.fetch(services.origin + path, {
        method,
        headers,
        ...(payload === undefined ? {} : { body: JSON.stringify(payload) }),
        credentials: 'include',
      });
    } catch (cause) {
      throw new YankiApiError({
        reason: 'transport',
        message: `${method} admin files: no response`,
        cause,
      });
    }
    const text = await response.text();
    if (response.status !== 200)
      throw new YankiApiError({
        reason: 'http',
        status: response.status,
        message: `${method} admin files answered ${String(response.status)}`,
      });
    try {
      return JSON.parse(text) as unknown;
    } catch {
      throw protocolError('the answer is not JSON');
    }
  }

  return {
    policy: async () => parsePolicy(await call('GET', '/api/v1/admin/files/policy')),
    setPolicy: async (policy) =>
      parsePolicy(
        await call('PUT', '/api/v1/admin/files/policy', {
          maxFileBytes: policy.maxFileBytes,
          blockedExtensions: policy.blockedExtensions,
          unscannedDownloadAllowed: policy.unscannedDownloadAllowed,
        }),
      ),
    files: async (state, page = {}) => {
      const query = new URLSearchParams({ state });
      if (page.limit !== undefined) query.set('limit', String(page.limit));
      if (page.cursor !== undefined) query.set('cursor', page.cursor);
      return parseFiles(await call('GET', `/api/v1/admin/files?${query.toString()}`));
    },
  };
}

/** Two policies say the same (the list compared as a set). */
export function samePolicy(a: FilePolicy, b: FilePolicy): boolean {
  if (
    a.maxFileBytes !== b.maxFileBytes ||
    a.unscannedDownloadAllowed !== b.unscannedDownloadAllowed
  )
    return false;
  const left = new Set(a.blockedExtensions);
  return (
    left.size === new Set(b.blockedExtensions).size &&
    b.blockedExtensions.every((item) => left.has(item))
  );
}
