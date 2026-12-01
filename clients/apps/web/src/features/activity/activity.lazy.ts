import { createLazyRoute } from '@tanstack/react-router';
import { ActivityPage } from './ActivityPage.tsx';

export const Route = createLazyRoute('/_app/activity')({ component: ActivityPage });
