import { useCallback, useEffect, useState } from 'react';
import { PortfolioApiError } from '../portfoliosApi';

export function scalpError(error: unknown) {
  return error instanceof Error ? error.message : 'The scalping request could not be completed.';
}

export function useScalpRead<T>(read: (signal: AbortSignal) => Promise<T>, interval = 0, revision = 0, suspended = false) {
  const [result, setResult] = useState<{ data?: T; error?: string; asOf?: Date }>({});
  const [version, setVersion] = useState(0);
  const refresh = useCallback(() => setVersion(n => n + 1), []);

  useEffect(() => {
    if (suspended) return;
    const controller = new AbortController();
    const { signal } = controller;
    let timer: number;
    async function poll() {
      if (document.hidden && interval) return;
      try {
        const data = await read(signal);
        if (!signal.aborted) setResult({ data, asOf: new Date() });
      } catch (error) {
        if (signal.aborted) return;
        const unavailable = error instanceof PortfolioApiError && [401, 403, 404].includes(error.status);
        setResult(previous => ({ ...(unavailable ? {} : previous), error: scalpError(error) }));
      }
      if (!signal.aborted && interval) timer = window.setTimeout(poll, interval);
    }
    void poll();
    if (interval) document.addEventListener('visibilitychange', refresh);
    return () => {
      controller.abort();
      window.clearTimeout(timer);
      document.removeEventListener('visibilitychange', refresh);
    };
  }, [read, interval, revision, version, suspended, refresh]);

  return { ...result, refresh, update: (data: T) => setResult({ data, asOf: new Date() }) };
}
