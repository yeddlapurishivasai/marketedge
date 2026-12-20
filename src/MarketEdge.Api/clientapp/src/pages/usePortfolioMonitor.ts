import { useCallback, useEffect, useState } from 'react';
import type { Market } from '../api';
import { fetchPortfolioMonitor, type PortfolioMonitor } from '../portfoliosApi';

export function usePortfolioMonitor(market?: Market) {
  const [data, setData] = useState<PortfolioMonitor>();
  const [error, setError] = useState('');
  const [version, setVersion] = useState(0);
  const refresh = useCallback(() => setVersion(n => n + 1), []);

  useEffect(() => {
    if (!market) return;
    const controller = new AbortController();
    const { signal } = controller;
    let timer: number;
    async function poll() {
      if (document.hidden || !market) return;
      try {
        const snapshot = await fetchPortfolioMonitor(market, signal);
        if (signal.aborted) return;
        setData(snapshot);
        setError('');
      } catch (e) {
        if (signal.aborted) return;
        setError(e instanceof Error ? e.message : 'Could not refresh portfolio status.');
      }
      timer = window.setTimeout(poll, 3000);
    }
    void poll();
    document.addEventListener('visibilitychange', refresh);
    return () => {
      controller.abort();
      window.clearTimeout(timer);
      document.removeEventListener('visibilitychange', refresh);
    };
  }, [market, version, refresh]);

  return { data, error, refresh };
}
