import type { CallRig } from '../callrig.ts';

export async function meeting(
  _rig: CallRig,
  _first: number,
  _ctx: { readonly out: string; log(line: string): void },
): Promise<Record<string, unknown>> {
  await Promise.resolve();
  return { todo: true };
}
