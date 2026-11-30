/**
 * Joins class names, skipping falsy parts. A component's `className` prop is for placement
 * (margin, width, flex, grid); restyling a kit component through it is not supported, because
 * which of two conflicting utilities wins depends on the stylesheet, not on their order here.
 */
export function cx(...parts: (string | false | null | undefined)[]): string {
  return parts.filter(Boolean).join(' ');
}
