/**
 * Feature levels (docs/protocol.md "Duyuru ve sürüm uyumu (T8)", docs/m3-plan.md P1, P19 b, g). A
 * node announces its level in `Welcome.featureLevel` (absent = 0, an M2 node).
 */

/** The level that carries M3: edits, reactions, threads, mentions, teams and every M3 endpoint. */
export const FEATURE_LEVEL_M3 = 3;

/**
 * The level that carries M4 (docs/protocol.md "Düzey 4 (T14)"): a send with attachments, an
 * empty-bodied edit, the upload, download, preview and group-rename routes.
 */
export const FEATURE_LEVEL_M4 = 4;

/**
 * The level that carries M5 (docs/protocol.md "Düzey 5 (T16)"): calls, meetings, devices and web
 * push (the separate entry `@yanki/core/calls`), and the read-cursor exception of the call card.
 */
export const FEATURE_LEVEL_M5 = 5;

/**
 * The level this client implements: 5, the M5 client rules (calls, meetings, devices and web push
 * through `@yanki/core/calls` and the web, the call card's read-cursor exception; m5-level5,
 * docs/m5-plan.md T16). Against a node that announces 4 the effective level is 4: no M5 endpoint
 * is called, nothing rings and the call card's rule stays the M4 one ("Düzey 5 (T16)"); against 3,
 * every M4 request also waits or is refused locally ("Düzey 4 (T14)"). The client flow runner gates
 * flows on it (`clientFlowGate` of `@yanki/test-utils`). Tests that need a lower level set
 * `ChatClientOptions.supportedFeatureLevel` instead of changing this constant.
 */
export const CLIENT_FEATURE_LEVEL = 5;

/**
 * The effective level (P19 g): `min(announced, supported)`, where `announced` is the latest
 * `Welcome`'s `featureLevel` (0 before the first) and `supported` the level this client implements.
 * `ChatState.featureLevel` carries it; M3 requests are sent, and M3 endpoints called, only while it
 * is at least {@link FEATURE_LEVEL_M3}.
 */
export function effectiveFeatureLevel(announced: number, supported: number): number {
  return Math.min(announced, supported);
}

/**
 * An M3 HTTP call refused locally because the effective level (`ChatState.featureLevel`) is below
 * {@link FEATURE_LEVEL_M3} (docs/m3-plan.md P19 g). The request was not sent. The gate is the
 * core's one gate: web packages do not check the level themselves; they show the view closed or
 * empty while `ChatState.featureLevel` is below 3, and treat this error as "not available yet".
 */
export class YankiFeatureLevelError extends Error {
  override readonly name = 'YankiFeatureLevelError';
  /** The member that was called, e.g. `TeamsApi.list`. */
  readonly seam: string;
  /** The level the call needs. */
  readonly required: number;
  /** The effective level at the time of the call. */
  readonly effective: number;

  constructor(seam: string, required: number, effective: number) {
    super(`${seam} needs feature level ${required.toString()} (effective ${effective.toString()})`);
    this.seam = seam;
    this.required = required;
    this.effective = effective;
  }
}

/** Type guard for {@link YankiFeatureLevelError}. */
export function isYankiFeatureLevelError(value: unknown): value is YankiFeatureLevelError {
  return value instanceof YankiFeatureLevelError;
}

/**
 * The gate: a copy of `api` whose `methods` (every method when absent) reject with
 * {@link YankiFeatureLevelError} while `level()` is below `required` ({@link FEATURE_LEVEL_M3} by
 * default; {@link FEATURE_LEVEL_M4} for the M4 routes), without calling the original. The other members are the same functions. `ChatClient` applies it to the modules of
 * the M3 HTTP routes ("Duyuru ve sürüm uyumu (T8)": the "HTTP API (M3)" table, the thread page,
 * the reaction detail, the user directory, search, the loss audit).
 */
export function gateFeatureLevel<T extends object>(
  api: T,
  name: string,
  level: () => number,
  methods?: readonly (keyof T & string)[],
  required = FEATURE_LEVEL_M3,
): T {
  const source = api as unknown as Record<string, unknown>;
  const gated: Record<string, unknown> = { ...source };
  for (const key of methods ?? Object.keys(source)) {
    const original = source[key];
    if (typeof original !== 'function') continue;
    gated[key] = (...args: unknown[]): unknown => {
      const effective = level();
      if (effective < required) {
        return Promise.reject(new YankiFeatureLevelError(`${name}.${key}`, required, effective));
      }
      return (original as (...a: unknown[]) => unknown).apply(api, args);
    };
  }
  return gated as unknown as T;
}
