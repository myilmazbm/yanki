// List settings under test, read from the page URL so the measurement can compare variants
// without rebuilding. Absent parameters mean "library default".

export interface ListSettings {
  /** Messages in the list at mount; the spike's question is 100k. */
  readonly loaded: number;
  /** `defaultItemHeight`: skips the probe render and seeds unmeasured rows. */
  readonly defaultItemHeight: number | undefined;
  /** `heightEstimates` computed per row from its content (text length, known image size). */
  readonly estimates: boolean;
  /** `increaseViewportBy` in pixels, both ends. */
  readonly increaseViewportBy: number;
  /** `overscan` in pixels (chunked rendering). */
  readonly overscan: number;
  /** `skipAnimationFrameInResizeObserver`. */
  readonly skipRaf: boolean;
  /** Wrap rows in `React.memo` (the product gets this from the React Compiler). */
  readonly memo: boolean;
}

function numberParam(params: URLSearchParams, name: string): number | undefined {
  const raw = params.get(name);
  if (raw === null || raw === '') return undefined;
  const value = Number(raw);
  return Number.isFinite(value) ? value : undefined;
}

export function readSettings(search: string): ListSettings {
  const params = new URLSearchParams(search);
  return {
    loaded: numberParam(params, 'loaded') ?? 100_000,
    defaultItemHeight: numberParam(params, 'defaultItemHeight'),
    estimates: params.get('estimates') === '1',
    increaseViewportBy: numberParam(params, 'increaseViewportBy') ?? 0,
    overscan: numberParam(params, 'overscan') ?? 0,
    skipRaf: params.get('skipRaf') === '1',
    memo: params.get('memo') !== '0',
  };
}
