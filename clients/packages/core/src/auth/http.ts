/** Subset of the WHATWG `Response` the auth client reads. */
export interface HttpResponseLike {
  readonly status: number;
  readonly headers: { get(name: string): string | null };
  text(): Promise<string>;
}

/** Subset of the WHATWG `RequestInit` the auth client sends. */
export interface HttpRequestInitLike {
  method: string;
  headers: Record<string, string>;
  body?: string;
  /**
   * `include` lets a browser or webview attach the session cookie and answer the Negotiate
   * challenge with the signed-in Windows account; `omit` sends neither.
   */
  credentials: 'include' | 'omit';
}

/**
 * The HTTP seam of `@yanki/core`: the global `fetch` of browsers, Node ≥ 22, React Native and
 * Tauri's webview all satisfy it structurally, and tests pass a fake. Core never reaches for a
 * global itself.
 */
export type HttpFetch = (url: string, init: HttpRequestInitLike) => Promise<HttpResponseLike>;
