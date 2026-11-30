import { useCallback } from 'react';
import type { FormEvent } from 'react';
import { extendPortfolioCalendar, fetchPortfolioCalendar } from '../portfolioOperationsApi';
import type { PortfolioId } from '../portfoliosApi';
import { displayMarket } from '../portfolioDisplay';
import { OperationsHeader, OperationsStatus } from './PortfolioOperationsStatus';
import { useOwnerOperations } from './portfolioOperationsState';

export function PortfolioCalendarSettings({ id, market, disabled, onExtended }: {
  id: PortfolioId; market: string; disabled: boolean; onExtended?: () => void;
}) {
  const load = useCallback((signal: AbortSignal) => fetchPortfolioCalendar(id, signal), [id]);
  const query = useOwnerOperations(load);
  const calendar = query.data;
  const busy = disabled || query.loading || query.pending;
  const yearEnd = calendar ? `${calendar.today.slice(0, 4)}-12-31` : '';
  const defaultThrough = calendar?.verifiedThrough && calendar.verifiedThrough > yearEnd
    ? calendar.verifiedThrough : yearEnd;

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy || !calendar) return;
    const through = String(new FormData(event.currentTarget).get('through') ?? '');
    void query.write(() => extendPortfolioCalendar(id, through),
      'Official calendar checked and missing sessions added. No watchlist or paper run was started.',
      () => onExtended?.());
  }

  return <section className="card portfolio-panel portfolio-operations" aria-label="Exchange calendar">
    <OperationsHeader title="Exchange calendar" refreshing={query.loading} busy={query.pending} onRefresh={query.refresh}>
      {displayMarket(market)} verified trading sessions
    </OperationsHeader>
    <OperationsStatus {...query} />
    {calendar && <>
      <p className="portfolio-ops-help">
        Weekday triggers still need verified exchange dates to skip holidays, honor early closes and keep
        watchlist picks valid for ten trading sessions. Extending this calendar does not run a watchlist,
        call a model or place paper trades.
      </p>
      <dl className="portfolio-ops-facts">
        <div><dt>Verified through</dt><dd>{calendar.verifiedThrough ?? 'No verified sessions'}</dd></div>
        <div><dt>Future verified sessions</dt><dd>{calendar.futureSessions} / {calendar.requiredSessions} required</dd></div>
        <div><dt>Watchlist calendar coverage</dt><dd>{calendar.watchlistReady ? 'Ready' : 'Needs extension or recent-session verification'}</dd></div>
      </dl>
      {!calendar.watchlistReady && <p className="portfolio-ops-help" role="status">
        Watchlist planning needs at least {calendar.requiredSessions} future verified sessions and a recent
        completed session. Refresh the calendar before running the watchlist again.
      </p>}
      <form className="portfolio-ops-section" onSubmit={submit}>
        <h3>Extend exchange calendar</h3>
        <p className="portfolio-muted">
          Fetch published {market === 'india' ? 'NSE' : 'NYSE'} holidays and session hours automatically.
          Dates are shared by all {displayMarket(market)} portfolios. Existing sessions are never silently
          replaced; conflicts need administrator review. Unpublished years cannot be extended.
        </p>
        <fieldset className="portfolio-fields" disabled={busy}>
          <label className="portfolio-field">
            <span className="form-label">Extend through (exchange-local date)</span>
            <input key={`${calendar.today}:${calendar.verifiedThrough}`} type="date" name="through"
              className="form-input" min={calendar.today} max={calendar.maxThrough}
              defaultValue={defaultThrough > calendar.maxThrough ? calendar.maxThrough : defaultThrough} required />
          </label>
        </fieldset>
        <button className="btn btn-primary" type="submit" disabled={busy}>
          {query.pending ? 'Verifying official dates...' : 'Extend from official calendar'}
        </button>
      </form>
    </>}
  </section>;
}
