import { useEffect, useRef, useState } from 'react';
import { PortfolioOperationsError } from '../portfolioOperationsApi';

type State<T> = { data?: T; loading: boolean; readError?: string };

function messageOf(error: unknown) {
  return error instanceof PortfolioOperationsError ? error.message : 'MarketEdge could not complete the request.';
}

export function useOwnerOperations<T>(read: (signal: AbortSignal) => Promise<T>) {
  const [state, setState] = useState<State<T>>({ loading: true });
  const [version, setVersion] = useState(0);
  const [pending, setPending] = useState(false);
  const [writeError, setWriteError] = useState('');
  const [notice, setNotice] = useState('');
  const busy = useRef(false);
  const current = useRef<AbortSignal | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    current.current = controller.signal;
    void read(controller.signal).then(data => {
      if (!controller.signal.aborted) setState({ data, loading: false });
    }, error => {
      if (!controller.signal.aborted) setState({ loading: false, readError: messageOf(error) });
    });
    return () => controller.abort();
  }, [read, version]);

  function refresh() {
    setState(previous => ({ ...previous, loading: true, readError: undefined }));
    setVersion(previous => previous + 1);
  }

  async function write<R>(action: () => Promise<R>, success: string, after?: (result: R) => void) {
    const active = current.current;
    if (!active || active.aborted || busy.current || state.loading || state.data === undefined) return false;
    busy.current = true;
    setPending(true);
    setWriteError('');
    setNotice('');
    try {
      const result = await action();
      if (!active.aborted) {
        after?.(result);
        setNotice(success);
        refresh();
      }
      return true;
    } catch (error) {
      if (!active.aborted) {
        setWriteError(messageOf(error));
        if (error instanceof PortfolioOperationsError && [401, 403, 404].includes(error.status)) {
          setState({ loading: false, readError: error.message });
        } else if (error instanceof PortfolioOperationsError && [409, 412].includes(error.status)) {
          refresh();
        }
      }
      return false;
    } finally {
      busy.current = false;
      if (!active.aborted) setPending(false);
    }
  }

  return { ...state, pending, writeError, notice, write, refresh };
}
