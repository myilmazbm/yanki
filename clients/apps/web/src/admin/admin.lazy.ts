import { createLazyRoute } from '@tanstack/react-router';
import { AdminPanel } from './AdminPanel.tsx';

export const Route = createLazyRoute('/_app/admin')({ component: AdminPanel });
