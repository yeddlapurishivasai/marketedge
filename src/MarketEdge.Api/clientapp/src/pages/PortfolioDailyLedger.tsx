import { useEffect, useState } from 'react';
import { fetchPortfolioActivity, type PortfolioActivityPage } from '../portfolioActivityApi';
import { displayNumber, moneyFormatter, pnlTone } from '../portfolioDisplay';
import type { PortfolioSummary } from '../portfoliosApi';
import './PortfolioDailyLedger.css';

const tradeLabels = { entry: 'Entry', exit: 'Exit', stop_move: 'SL update' };
const tradeKinds = ['entry', 'exit', 'stop_move'] as const;
const pluralLabels = { entry: 'Entries', exit: 'Exits', stop_move: 'SL updates' };
const detailLabels: Record<string, string> = {
  watchlist_preview_saved: 'Unpublished watchlist preview',
  watchlist_added: 'Approved watchlist additions',
  watchlist_review_stopped: 'Watchlist review stopped',
  plan_published: 'Watchlist published',
  agent_grant: 'Legacy permissions',
  skip: 'Skipped check',
};

export function PortfolioActivityDays({ page, currency, scalping = false }: {
  page: PortfolioActivityPage; currency: string; scalping?: boolean;
}) {
  const money = moneyFormatter(currency);
  const clock = new Intl.DateTimeFormat('en-GB', {
    timeZone: page.timeZone, hour: '2-digit', minute: '2-digit', second: '2-digit', timeZoneName: 'shortOffset',
  });
  const time = (at: string) => <time dateTime={at}>{clock.format(new Date(at))}</time>;
  if (!page.days.length) return <p className="portfolio-muted">No activity recorded yet.</p>;
  return <>
    <p className="portfolio-muted">Exchange time · {page.timeZone}</p>
    {page.days.map(day => <section key={day.date} className="portfolio-ledger-day" aria-label={day.date}>
      <h3><time dateTime={day.date}>{day.date}</time>
        {!scalping && tradeKinds.map(kind => {
          const count = day.trades.filter(t => t.kind === kind).length;
          return <span key={kind}>{count} {count === 1 ? tradeLabels[kind] : pluralLabels[kind]}</span>;
        })}
      </h3>
      {!scalping && (day.trades.length ? <ol aria-label="Trades and stop changes">
        {day.trades.map(trade => <li key={trade.id} className={`portfolio-ledger-trade trade-${trade.kind}`}>
          <div>
            {time(trade.at)}
            <strong>{trade.ticker || '—'} · {tradeLabels[trade.kind]}</strong>
          </div>
          <dl className="portfolio-row-facts">
            <div><dt>Quantity</dt><dd>{displayNumber(trade.quantity)}</dd></div>
            <div><dt>Price</dt><dd>{money(trade.price)}</dd></div>
            <div><dt>Fee</dt><dd>{money(trade.fee)}</dd></div>
            <div><dt>Old stop</dt><dd>{money(trade.previousStop)}</dd></div>
            <div><dt>New stop</dt><dd>{money(trade.stop)}</dd></div>
            <div><dt>Realized P&amp;L</dt><dd className={`portfolio-pnl is-${pnlTone(trade.realizedPnl)}`}>
              {money(trade.realizedPnl)}
            </dd></div>
          </dl>
          <p><span className="portfolio-muted">Reason: </span>{trade.reason?.replaceAll('_', ' ') || '—'}
            {trade.replacementReason && <> · {trade.replacementReason}</>}</p>
        </li>)}
      </ol> : <p className="portfolio-muted">No trades or stop changes.</p>)}
      {!!day.details.length && <details open={scalping}>
        <summary>{scalping ? 'Portfolio activity' : 'Funding, watchlist, voids and check history'} ({day.details.length})</summary>
        <ol>{day.details.map(item => <li key={item.id} className="portfolio-ledger-detail">
          {time(item.at)}
          <strong>{detailLabels[item.kind] ?? item.kind.replaceAll('_', ' ')}</strong>
          {item.amount != null && (!scalping || currency === 'INR') && <span>{money(item.amount)}</span>}
          {item.detail && <span>{item.kind === 'created' ? 'Paper portfolio created.' : item.detail}</span>}
        </li>)}</ol>
      </details>}
    </section>)}
  </>;
}

export function PortfolioDailyLedger({ portfolio }: { portfolio: PortfolioSummary }) {
  const [cursors, setCursors] = useState<string[]>([]);
  const [result, setResult] = useState<{ page?: PortfolioActivityPage; error?: string }>();
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    void fetchPortfolioActivity(portfolio.id, cursors.at(-1), signal).then(
      page => { if (!signal.aborted) setResult({ page }); },
      error => { if (!signal.aborted) setResult({ error: error?.message || 'Could not load portfolio activity.' }); },
    );
    return () => controller.abort();
  }, [portfolio, cursors]);

  function load(next: string[]) {
    setResult(undefined);
    setCursors(next);
  }

  const next = result?.page?.nextBefore;
  return <section className="card portfolio-panel" id="portfolio-activity" aria-labelledby="portfolio-activity-title">
    <div className="portfolio-ledger-nav">
      <h2 id="portfolio-activity-title">Activity</h2>
      <button type="button" className="btn btn-outline btn-sm" disabled={!result || !cursors.length}
        onClick={() => load(cursors.slice(0, -1))}>Newer days</button>
      <button type="button" className="btn btn-outline btn-sm" disabled={!next}
        onClick={() => next && load([...cursors, next])}>Older days</button>
    </div>
    {!result && <p role="status">Loading activity…</p>}
    {result?.error && <div className="error-box" role="alert">
      {result.error} <button type="button" className="btn btn-outline btn-sm" onClick={() => load([...cursors])}>Retry</button>
    </div>}
    {result?.page && <PortfolioActivityDays page={result.page} currency={portfolio.currency}
      scalping={portfolio.strategy === 'intraday_options_scalping'} />}
  </section>;
}
