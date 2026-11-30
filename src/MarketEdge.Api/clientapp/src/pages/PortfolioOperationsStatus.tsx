import type { ReactNode } from 'react';

export function OperationsHeader({ title, children, refreshing, busy, onRefresh }: {
  title: string; children: ReactNode; refreshing: boolean; busy?: boolean; onRefresh: () => void;
}) {
  return <header className="portfolio-ops-header">
    <div><h2>{title}</h2><p className="portfolio-muted">{children}</p></div>
    <button className="btn btn-outline btn-sm" type="button" disabled={refreshing || busy} onClick={onRefresh}
      aria-label={`Refresh ${title}`}>{refreshing ? 'Refreshing…' : 'Refresh'}</button>
  </header>;
}

export function OperationsStatus({ loading, readError, writeError, pending, notice }: {
  loading: boolean; readError?: string; writeError?: string; pending?: boolean; notice?: string;
}) {
  return <>
    {loading && <p className="portfolio-muted" role="status">Loading current state…</p>}
    {pending && <p className="portfolio-muted" role="status">Saving…</p>}
    {(readError || writeError) && <div className="error-box" role="alert">{readError || writeError}</div>}
    {notice && <p className="portfolio-notice" role="status">{notice}</p>}
  </>;
}
