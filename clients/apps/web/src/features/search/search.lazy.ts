import { createLazyRoute } from '@tanstack/react-router';
import { SearchPage } from './SearchPage.tsx';

export const Route = createLazyRoute('/_app/search')({ component: SearchPage });
