/**
 * The error every M3 seam of `@yanki/core` throws (or rejects with) until the wave-1 package that
 * owns it fills the body (docs/m3-plan.md §4, `m3-contracts-seams`). A stub never returns an empty
 * success: an app that calls one learns at once which seam is missing and who fills it.
 */
export class YankiNotImplementedError extends Error {
  override readonly name = 'YankiNotImplementedError';
  /** The member that was called, e.g. `ChatClient.editMessage`. */
  readonly seam: string;
  /** The package that fills it, e.g. `m3-client-engine`. */
  readonly owner: string;

  constructor(seam: string, owner: string) {
    super(`${seam} is not implemented yet (${owner})`);
    this.seam = seam;
    this.owner = owner;
  }
}

/** Type guard for {@link YankiNotImplementedError}. */
export function isYankiNotImplementedError(value: unknown): value is YankiNotImplementedError {
  return value instanceof YankiNotImplementedError;
}

/** Throws a {@link YankiNotImplementedError}. */
export function notImplemented(seam: string, owner: string): never {
  throw new YankiNotImplementedError(seam, owner);
}

/** A rejected promise with a {@link YankiNotImplementedError}, for async members. */
export function notImplementedAsync<T>(seam: string, owner: string): Promise<T> {
  return Promise.reject(new YankiNotImplementedError(seam, owner));
}
