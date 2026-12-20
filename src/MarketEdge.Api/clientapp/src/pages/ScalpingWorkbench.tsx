import { useCallback, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import { Pause, Play, Radio } from 'lucide-react';
import type { Market } from '../api';
import { fetchPortfolioCatalog } from '../portfolioCatalogApi';
import { displayNumber, moneyFormatter, portfolioLink } from '../portfolioDisplay';
import { fetchScalping, saveScalping, setScalping, type MonitorRow, type PortfolioSummary, type ScalpSettings } from '../portfoliosApi';
import { exchangeDate, exchangeTime, exchangeZone, isProcessing } from '../scalpingDisplay';
import { PortfolioDailyLedger } from './PortfolioDailyLedger';
import { RunHistory, ScalpRun } from './ScalpRun';
import { ScalpSettingsForm } from './ScalpSettingsForm';
import { ScalpSimulation } from './ScalpSimulation';
import { scalpError, useScalpRead } from './useScalpRead';
import './ScalpingWorkbench.css';

const inr = moneyFormatter('INR');

export function ScalpingWorkbench({ id, market, portfolio, row, tab, disabled, refreshVersion, refresh, archive, editCapital }: {
  id: string; market: Market; portfolio: PortfolioSummary; row?: MonitorRow; tab: string; disabled: boolean; refreshVersion: number;
  refresh: () => void; archive: () => void; editCapital: () => void;
}) {
  const { archived } = portfolio;
  const india = market === 'india';
  const [busy, setBusy] = useState(false);
  const working = useRef(false);
  const [draft, setDraft] = useState(0);
  const [notice, setNotice] = useState('');
  const [error, setError] = useState('');
  const read = useCallback((signal: AbortSignal) => fetchScalping(id, signal), [id]);
  const dashboard = useScalpRead(read, tab === 'positions' ? 3000 : 15000, refreshVersion, busy);
  const data = dashboard.data;
  const needsCatalog = !archived && (tab === 'settings' || tab === 'simulation');
  const catalog = useScalpRead(fetchPortfolioCatalog, 30000, refreshVersion, !needsCatalog);
  const locked = disabled || busy || archived || !!dashboard.error;
  const settings = data?.settings;
  const today = data?.today;
  const current = !!today && !!dashboard.asOf && today.run.date === exchangeDate(market, dashboard.asOf);
  const closed = current && ['completed', 'failed', 'locked'].includes(today.run.status);
  const bar = today?.bars.at(-1);
  const age = bar && dashboard.asOf && Math.floor((dashboard.asOf.getTime() - Date.parse(bar.start) - 60_000) / 1000);
  const exposed = !!row?.positions || (data?.history.some(r => r.unsettled > 0) ?? false) || !!today?.run.unsettled;
  const inSession = data?.running || data?.history.some(run => isProcessing(run.status));

  async function write(next?: ScalpSettings) {
    if (working.current || locked || !data || (!next && !settings)) return;
    working.current = true;
    setBusy(true);
    setError('');
    setNotice('');
    try {
      const result = next ? await saveScalping(id, next) : await setScalping(id, !data.running, settings!.version);
      dashboard.update(result);
      if (next) setDraft(n => n + 1);
      setNotice(next ? 'Daily settings saved.' : data.running ? 'New entries paused. Exit monitoring continues.' : 'Daily session started.');
      refresh();
    } catch (e) {
      setError(scalpError(e));
      catalog.refresh();
    } finally {
      working.current = false;
      setBusy(false);
    }
  }

  return <div className="scalp-stack">
    <div className="scalp-row">
      <h3><Radio size={17} />{india ? tab === 'simulation' ? 'NIFTY 50 · replay' : 'NIFTY 50 · streaming spot' : 'QQQ · experimental'}</h3>
      <span>{india ? 'Paper ATM premiums · IST' : 'Delayed one-minute bars · points only · ET'}</span>
    </div>
    {dashboard.error && <div className="error-box" role="alert">{dashboard.error}{' '}
      {data && 'Showing last known state. '}
      <button type="button" className="btn btn-outline btn-sm" onClick={dashboard.refresh}>Retry read</button></div>}
    {!data && !dashboard.error && <p role="status">Loading scalping portfolio…</p>}
    {error && <div className="error-box" role="alert">{error}</div>}
    {notice && <p role="status" className="portfolio-notice">{notice}</p>}
    {needsCatalog && catalog.error && <div className="error-box" role="alert">{catalog.error}{' '}
      <button type="button" className="btn btn-outline btn-sm" onClick={catalog.refresh}>Refresh catalog</button></div>}
    {needsCatalog && !catalog.data && !catalog.error && <p role="status">Loading models and verified topics…</p>}
    {data && tab === 'positions' && <>
      <section className="scalp-panel">
        <div className="scalp-row">
          <span className={`run-state ${!data.online || dashboard.error ? 'is-failed' : data.running ? 'is-running' : ''}`} role="status">
            {archived ? 'Archived' : dashboard.error ? 'Status unavailable' : !settings ? 'Not configured' : !data.online ? 'Scalping worker offline'
              : data.running ? 'Monitoring' : row?.scalpingStatus ?? 'Not running'}
          </span>
          {!archived && (settings ? <button type="button" className={`run-command${data.running ? ' is-stop' : ''}`}
            onClick={() => void write()} disabled={locked || (!data.running && (!data.online || !!data.blocker || closed))}>
            {data.running ? <><Pause size={14} />Pause entries</> : <><Play size={14} />Start today</>}
          </button> : <Link to={portfolioLink(market, id, 'settings')}>Set up daily session</Link>)}
        </div>
        {data.blocker && <p className="scalp-warning" role="status">{data.blocker}</p>}
        {current && today.run.status === 'locked' && <p>Daily limit reached. No further entries today.</p>}
        {settings && <>
          <p>{settings.autoStart ? 'Auto-start at market open' : 'Manual start'} · {row?.model ?? `Model v${settings.modelVersion}`}
            {' '}· Today’s review spend: USD {current ? displayNumber(today.run.spentUsd) : '—'} / {displayNumber(settings.budgetUsd)}</p>
          <p>{row?.nextCheck ? `Next check ${exchangeTime(market, row.nextCheck)} ${exchangeZone[market]}` : 'No next check reported'}
            {current && age != null && age >= 0 && ` · Last candle closed ${age < 60 ? `${age}s` : `${Math.floor(age / 60)} min`} ago`}
            {' '}· {row?.positions ?? '—'} open</p>
          {data.running && <small>Pausing blocks new entries, not protective exits or square-off.</small>}
        </>}
      </section>
      {today ? <>
        {!current && <p>Latest recorded session · no session for today yet.</p>}
        <ScalpRun key={today.run.id} market={market} view={today} />
      </> : <p>No daily sessions recorded yet. The worker will check market hours and data before scanning.</p>}
    </>}
    {data && tab === 'simulation' && <ScalpSimulation id={id} market={market} dashboard={data} catalog={catalog.data}
      refreshVersion={refreshVersion} archived={archived} disabled={locked || !!catalog.error} />}
    {data && tab === 'activity' && <>
      <RunHistory market={market} id={id} rows={data.history} refreshVersion={refreshVersion} />
      <PortfolioDailyLedger portfolio={portfolio} />
    </>}
    {data && tab === 'settings' && (archived ? <p>Archived portfolio · read only</p> : <>
      {catalog.data && <ScalpSettingsForm key={draft} saved={data.settings} catalog={catalog.data} market={market}
        refreshVersion={refreshVersion} disabled={locked || !!catalog.error} onSave={next => void write(next)}
        reset={() => { setDraft(n => n + 1); setNotice(''); setError(''); }} />}
      <section className="scalp-panel">
        {india && <div className="scalp-row">
          <div><h3>Paper capital · INR</h3>
            <p>Initial {inr(portfolio.initialCapital)} · Available {inr(portfolio.cash)}</p>
          </div>
          <button type="button" className="btn btn-outline btn-sm" disabled={locked || exposed || inSession || !row}
            onClick={editCapital} aria-haspopup="dialog">Edit initial capital</button>
        </div>}
        <div className="scalp-row">
          <p>{exposed ? 'Open or unsettled trades must resolve before changes.' : inSession
            ? 'Wait for the session to finish before making changes.' : 'Archiving makes this portfolio read-only.'}</p>
          <button type="button" className="btn btn-outline btn-sm" disabled={locked || exposed || inSession || !row}
            onClick={archive} aria-haspopup="dialog">Archive portfolio</button>
        </div>
      </section>
    </>)}
  </div>;
}
