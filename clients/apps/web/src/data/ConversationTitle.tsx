import { TEAM_SEPARATOR } from './hooks.ts';
import type { ConversationTitle } from './hooks.ts';

/**
 * A conversation's name where it is drawn (P20 (fz)): the name, then a channel's team as muted
 * secondary text on the same line. One run of text ("Genel · Operasyon"), so the accessible name
 * and a text match read both in that order; a truncating parent cuts the team first.
 */
export function ConversationTitleText({ title }: { readonly title: ConversationTitle }) {
  if (title.team === undefined) return <>{title.name}</>;
  return (
    <>
      {title.name}
      <span className="font-normal text-fg-muted">
        {TEAM_SEPARATOR}
        {title.team}
      </span>
    </>
  );
}
