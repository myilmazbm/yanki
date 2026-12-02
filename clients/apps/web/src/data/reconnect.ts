import { isYankiApiError } from '@yanki/core';
import { useEffect, useRef } from 'react';
import { useConnectionState } from '../platform/connection.ts';

/**
 * Runs `retry` when the connection state returns to open (not on the first render): a failed load
 * is tried again by itself. Once per return: a read that fails again waits for the next one, so
 * nothing loops. Here, not in the shell, so the data layer's own reads use it too (P20 (ha) 5).
 */
export function useRetryOnReconnect(retry: () => void): void {
  const online = useConnectionState() === 'online';
  const was = useRef(online);
  const latest = useRef(retry);
  useEffect(() => {
    latest.current = retry;
  });
  useEffect(() => {
    const returned = online && !was.current;
    was.current = online;
    if (returned) latest.current();
  }, [online]);
}

/**
 * An answer of the server (a status code), as opposed to a request that did not reach it: a read
 * that got one is not tried again when the connection returns, its screen keeps "Try again".
 */
export function isHttpAnswer(error: unknown): boolean {
  return isYankiApiError(error) && error.reason === 'http';
}
