import { useState, type ReactNode } from 'react';
import { Link } from 'react-router-dom';
import { Activity, ArrowUpRight, Briefcase, ListChecks, Moon, Play, Search, Settings2, Square, Sun, Workflow } from 'lucide-react';
import type { Market } from '../api';
import { displayNumber, isPortfolioStrategy, portfolioLink, portfolioStrategies } from '../portfolioDisplay';
import { exchangeTime, exchangeZone } from '../scalpingDisplay';
import { setDaily, stopWatchlist, type MonitorRow, type PortfolioMonitor } from '../portfoliosApi';
import './PortfolioRuns.css';

const time = new Intl.DateTimeFormat('en-IN', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23', timeZone: 'Asia/Kolkata' });
const stamp = new Intl.DateTimeFormat('en-IN', {
  day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23', timeZone: 'Asia/Kolkata',
});
const at = (value: string) => `${stamp.format(new Date(value))} IST`;
const reviewing = (row: MonitorRow) => row.review?.status === 'running' || row.review?.status === 'queued';
const scalping = (row: MonitorRow) => row.strategy === 'intraday_options_scalping';
const active = (row: MonitorRow) => scalping(row) ? row.scalpingStatus === 'running' || row.scalpingStatus === 'restarting' || row.positions > 0 : !!row.startedAt || reviewing(row);
const attention = (row: MonitorRow, readOnly = false) => scalping(row) ? !row.version || ['attention', 'failed', 'offline'].includes(row.scalpingStatus ?? '')
  : row.strategy === 'long_swing' && (!row.version ||
    row.daily?.status === 'failed' || row.review?.status === 'failed' || (!readOnly && row.nightlyEnabled && !row.model));

function ScalpStatus({ row, stale }: { row: MonitorRow; stale: boolean }) {
  return <span className={`run-state ${stale ? '' : attention(row) ? 'is-failed' : active(row) ? 'is-running' : ''}`}>
    {stale ? 'Status unavailable' : row.scalpingStatus ?? (row.version ? 'Ready' : 'Not set up')}
  </span>;
}

type MonitorProps = { snapshot: PortfolioMonitor; stale: boolean; refresh: () => void };

export function WorkerStatus({ market, snapshot, stale }: Pick<MonitorProps, 'snapshot' | 'stale'> & { market: Market }) {
  return <div className="run-worker">
    <span className={`run-state ${stale ? '' : snapshot.workerOnline ? 'is-online' : 'is-failed'}`}>
      {stale ? 'Status unavailable' : snapshot.workerOnline ? 'Worker online' : 'Worker offline'}
    </span>
    <span>{snapshot.marketOpen ? 'Market open' : 'Market closed'} · Updated {exchangeTime(market, snapshot.asOf)} {exchangeZone[market]}</span>
  </div>;
}

export function StopReviewButton({ id, name, jobId, refresh }: {
  id: string; name: string; jobId: string; refresh: () => void;
}) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  async function stop() {
    if (busy || !window.confirm(`Stop the current review for ${name}? It won't publish or retry automatically. Model calls already sent may still cost money. The nightly schedule stays unchanged.`)) return;
    setBusy(true);
    setError('');
    try {
      await stopWatchlist(id, jobId);
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Unable to stop the review.');
    } finally {
      setBusy(false);
      refresh();
    }
  }
  return <>
    <button data-admin type="button" className="run-command is-stop" disabled={busy} onClick={() => void stop()}>
      <Square size={11} fill="currentColor" />{busy ? 'Stopping...' : 'Stop review'}
    </button>
    {error && <p className="run-problem" role="alert">{error}</p>}
  </>;
}

export function PortfolioRuns({ row, snapshot, stale, refresh }: MonitorProps & { row: MonitorRow }) {
  const [busy, setBusy] = useState<'start' | 'stop'>();
  const [error, setError] = useState('');
  const { review, daily } = row;
  const online = snapshot.workerOnline && !stale;
  const checking = !!row.startedAt;
  const inReview = reviewing(row);
  const running = online && checking;
  const dailyFailed = daily?.status === 'failed' && (!row.startedAt || Date.parse(daily.at) >= Date.parse(row.startedAt));
  const dailyLabel = checking ? (online ? 'Running' : 'Not reporting') : row.stoppedToday ? 'Stopped today'
    : !row.version ? 'Not set up' : !snapshot.marketOpen ? 'Market closed' : row.canStart ? 'Ready' : 'Setup needed';
  const nightlyLabel = review?.status === 'running' && !online ? 'Not reporting'
    : review ? { running: 'Running', queued: 'Queued', completed: 'Completed', failed: 'Failed', stopped: 'Stopped' }[review.status]
      : !snapshot.readOnly && !row.model ? 'No model' : row.nightlyEnabled ? 'Scheduled' : 'Manual';
  const dailyInfo = checking && running
    ? daily?.status === 'running' ? 'Checking prices' : row.nextCheck ? `Next check ${time.format(new Date(row.nextCheck))} IST` : 'Monitoring prices'
    : row.autoStart ? 'Auto-start at market open' : row.version ? 'Manual start' : 'Configure in Settings';
  const reviewInfo = inReview ? (online ? row.reviewStage ?? 'Waiting for worker' : 'Waiting for connection')
    : row.reviewStage ?? (row.nightlyEnabled && row.model ? `Nightly at ${row.nightlyTime} IST` : row.model ? 'Run nightly off' : 'Select a model in Settings');

  async function command(action: 'start' | 'stop') {
    if (busy) return;
    if (action === 'stop' && !window.confirm(`Stop ${row.name} for today? This also stops exits and simulated stop-loss checks. Positions stay open.`)) return;
    setBusy(action);
    setError('');
    try {
      await setDaily(row.id, action === 'start', row.version);
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Unable to update the run.');
    } finally {
      setBusy(undefined);
      refresh();
    }
  }

  return <section className="portfolio-runs" aria-label={`${row.name} run controls`}>
    <div className="run-lane">
      <div className="run-label"><Sun size={16} />Daily simulation</div>
      <div className="run-action">
        <span role="status" className={`run-state ${running ? 'is-running' : ''}`}>{dailyLabel}</span>
        {!snapshot.readOnly && (checking || row.canStart) && <button type="button" className={`run-command ${checking ? 'is-stop' : ''}`}
          disabled={!!busy || (!checking && !online)} onClick={() => void command(checking ? 'stop' : 'start')}>
          {checking ? <Square size={11} fill="currentColor" /> : <Play size={12} fill="currentColor" />}
          {busy === 'stop' ? 'Stopping...' : busy === 'start' ? 'Starting...' : checking ? 'Stop today' : 'Start today'}
        </button>}
      </div>
      <p>{snapshot.readOnly && !checking ? 'Paper trading' : dailyInfo}</p>
      {row.startedAt && <small>Started {at(row.startedAt)}</small>}
      {daily && !checking && <small>Last check: {daily.status} · {at(daily.at)}</small>}
      {dailyFailed && <p className="run-problem">Last check failed. {daily.detail}</p>}
    </div>
    <div className="run-lane">
      <div className="run-label"><Moon size={16} />Nightly review</div>
      <div className="run-action">
        <span role="status" className={`run-state ${inReview && online ? 'is-running' : review?.status === 'failed' ? 'is-failed' : review?.status === 'completed' ? 'is-online' : ''}`}>{nightlyLabel}</span>
        {!snapshot.readOnly && inReview && review && <StopReviewButton key={review.id} id={row.id} name={row.name} jobId={review.id} refresh={refresh} />}
      </div>
      <p>{snapshot.readOnly ? row.reviewStage ?? 'Watchlist review' : reviewInfo}{row.model && ` · ${row.model}`}</p>
      {review && <small className="review-stamp">{review.status === 'running' ? 'Started ' : 'Last update '}{at(review.at)}</small>}
      {review?.status === 'failed' && <p className="run-problem">{review.detail ?? 'Review failed. Check Activity.'}</p>}
    </div>
    {error && <p role="alert" className="run-problem">{error}</p>}
  </section>;
}

export function PortfolioBoard({ market, snapshot, stale, refresh, selected, tab, children }: {
  market: Market; snapshot?: PortfolioMonitor; stale: boolean; refresh: () => void;
  selected?: string; tab: string | null; children?: ReactNode;
}) {
  const rows = snapshot?.portfolios ?? [];
  const [filter, setFilter] = useState('All');
  const [search, setSearch] = useState('');
  const filters = [
    { label: 'All', matches: () => true },
    { label: 'Active', matches: (row: MonitorRow) => !stale && (scalping(row) || !!snapshot?.workerOnline) && active(row) },
    { label: 'Needs attention', matches: (row: MonitorRow) => attention(row, snapshot?.readOnly) || (!scalping(row) && active(row) && !snapshot?.workerOnline) },
  ];
  const current = filters.find(f => f.label === filter);
  const term = search.trim().toLowerCase();
  const visible = rows.filter(row => current?.matches(row) && `${row.name} ${row.model ?? ''}`.toLowerCase().includes(term));
  const filtersBar = <div className="run-filters">
      <div role="group" aria-label="Filter portfolios">
        {filters.map(f => <button key={f.label} type="button" aria-pressed={filter === f.label} onClick={() => setFilter(f.label)}>
          {f.label} <span>{rows.filter(f.matches).length}</span>
        </button>)}
      </div>
      <label><Search size={16} /><input type="search" placeholder="Search name or model" aria-label="Search name or model"
        value={search} onChange={e => setSearch(e.target.value)} /></label>
    </div>;
  if (selected) return <div className={`portfolio-workspace${rows.length > 1 ? ' has-rail' : ''}`}>
      {rows.length > 1 && <aside className="portfolio-rail" aria-label="Switch portfolio">
        {filtersBar}
        <nav aria-label="Portfolios">
          {visible.map(row => <Link key={row.id} to={portfolioLink(market, row.id, tab)} replace
            aria-current={row.id === selected ? 'page' : undefined}>
            <strong>{row.name}</strong>
            {scalping(row) ? <>
              <span>{row.positions} open · {displayNumber(row.todayPoints)} pts today</span>
              <ScalpStatus row={row} stale={stale} />
            </> : <><span>{row.positions} positions · {row.watchlist} watching</span>
            <span className={`run-state ${active(row) && snapshot?.workerOnline && !stale ? 'is-running' : ''}`}>
              {stale || !snapshot?.workerOnline ? 'Not reporting' : reviewing(row) ? 'Review ' + row.review?.status
                : row.startedAt ? 'Simulation running' : row.stoppedToday ? 'Stopped today' : row.model ?? 'Paper only'}
            </span></>}
          </Link>)}
          {!visible.length && <p className="portfolio-muted">No matches.</p>}
        </nav>
      </aside>}
      <div className="portfolio-focus">{children}</div>
  </div>;
  if (!snapshot || !rows.length) return null;
  return <>
    {filtersBar}
    {!visible.length && <p className="portfolio-muted">No portfolios match these filters.</p>}
    <div className="portfolio-board">
      {visible.map(row => {
        const link = portfolioLink(market, row.id);
        return <article key={row.id} className="portfolio-tile" aria-label={row.name}>
          <header>
            <span className="run-icon"><Workflow size={20} /></span>
            <div><Link to={link}>{row.name} <ArrowUpRight size={16} /></Link>
              <p>{isPortfolioStrategy(row.strategy) ? portfolioStrategies[row.strategy] : row.strategy}</p>
            </div>
            <span className="badge portfolio-status">Paper only</span>
          </header>
          {scalping(row) ? <section className="portfolio-runs" aria-label="Daily scalping status">
            <div className="run-lane">
              <div className="run-label"><Sun size={16} />{market === 'india' ? 'NIFTY 50 · stream' : 'QQQ · experimental'}</div>
              <div className="run-action"><ScalpStatus row={row} stale={stale} /></div>
              <p>{snapshot.readOnly ? 'Shared paper session' : row.model ?? 'Configure in Settings'}</p>
            </div>
            <div className="run-lane">
              <div className="run-label"><Activity size={16} />Today</div>
              <div className="run-action"><strong>{displayNumber(row.todayPoints)} pts</strong></div>
              <p>{market === 'india' ? 'Spot points · paper premiums' : 'Delayed bars · points only'}</p>
            </div>
          </section> : row.strategy === 'long_swing' ? <PortfolioRuns snapshot={snapshot} stale={stale} refresh={refresh} row={row} />
            : <p className="portfolio-muted manual-strategy">Manual portfolio · No automated checks</p>}
          <footer>
            {scalping(row) ? <>
              <Link to={link}><Sun size={15} /> Daily · <b>{row.positions}</b> open</Link>
              <Link to={portfolioLink(market, row.id, 'simulation')}><Play size={15} /> Simulation</Link>
            </> : <>
              <Link to={link}><Briefcase size={15} /> Positions <b>{row.positions}</b></Link>
              <Link to={portfolioLink(market, row.id, 'watchlist')}><ListChecks size={16} /> Watchlist <b>{row.watchlist}</b></Link>
            </>}
            <Link to={portfolioLink(market, row.id, 'activity')}><Activity size={15} /> Activity</Link>
            {!snapshot.readOnly && <Link to={portfolioLink(market, row.id, 'settings')} aria-label={`${row.name} settings`} title="Settings"><Settings2 size={17} /></Link>}
          </footer>
        </article>;
      })}
    </div>
  </>;
}
