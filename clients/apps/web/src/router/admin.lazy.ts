import { createLazyRoute } from '@tanstack/react-router';
import { AdminPlaceholder } from '../shell/AdminPlaceholder.tsx';

export const Route = createLazyRoute('/_app/admin')({ component: AdminPlaceholder });
