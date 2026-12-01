/**
 * The `seq` search parameter of the conversation route: a positive decimal integer, anything
 * else is no target (a hand-edited URL opens the conversation at its usual place).
 */
export function parseSeq(value: unknown): bigint | undefined {
  const text = typeof value === 'number' ? String(value) : value;
  if (typeof text !== 'string' || !/^(?!0)\d{1,19}$/.test(text)) return undefined;
  return BigInt(text);
}
