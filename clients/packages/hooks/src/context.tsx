import type { ChatClient } from '@yanki/core';
import { createContext, use } from 'react';
import type { ReactNode } from 'react';

const ChatClientContext = createContext<ChatClient | null>(null);

/**
 * Makes a started {@link ChatClient} available to the hooks below it. The app renders it only
 * while the client runs (one signed-in session, the active tab); a new client is a new provider
 * value, and every hook below re-subscribes to it.
 */
export function ChatClientProvider({
  client,
  children,
}: {
  readonly client: ChatClient;
  readonly children: ReactNode;
}) {
  return <ChatClientContext value={client}>{children}</ChatClientContext>;
}

/** The running chat client. Throws outside a {@link ChatClientProvider}. */
export function useChatClient(): ChatClient {
  const client = use(ChatClientContext);
  if (client === null) throw new Error('useChatClient outside ChatClientProvider');
  return client;
}

/** The running chat client, or `null` outside a {@link ChatClientProvider}. */
export function useOptionalChatClient(): ChatClient | null {
  return use(ChatClientContext);
}
