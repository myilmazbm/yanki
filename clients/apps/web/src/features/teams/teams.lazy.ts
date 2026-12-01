import { createLazyRoute } from '@tanstack/react-router';
import { NoTeam, TeamsSection } from './TeamsSection.tsx';
import { TeamPage } from './TeamPage.tsx';

export const Route = createLazyRoute('/_app/teams')({ component: TeamsSection });
export const IndexRoute = createLazyRoute('/_app/teams/')({ component: NoTeam });
export const TeamRoute = createLazyRoute('/_app/teams/$teamId')({ component: TeamPage });
