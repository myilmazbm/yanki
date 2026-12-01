import { createLazyRoute } from '@tanstack/react-router';
import { NewChatPage } from './NewChatPage.tsx';

export const Route = createLazyRoute('/_app/chat/new')({ component: NewChatPage });
