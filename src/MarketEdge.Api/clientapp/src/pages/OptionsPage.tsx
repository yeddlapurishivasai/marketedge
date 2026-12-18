import { useEffect, useState } from 'react';
import { NavLink, useSearchParams } from 'react-router-dom';
import { AlertCircle, ChevronDown, ChevronLeft, ChevronRight, ExternalLink, LoaderCircle, RefreshCw } from 'lucide-react';
import {
  disconnectOptions, fetchIndexFundamentals, fetchOptionsConnection, startOptionsLogin,
} from '../optionsApi';
import type { BrokerConnection, FundamentalGrowth, IndexCode, IndexFundamentals } from '../optionsApi';
import './OptionsPage.css';
import OptionsTechnicals from './OptionsTechnicals';
import OptionsChain from './OptionsChain';
import OptionsAnalysis from './OptionsAnalysis';
import useOptionsWorkspace from './useOptionsWorkspace';
import { format, instant } from './optionsFormat';

const message = (error: unknown) => error instanceof Error ? error.message : 'The request failed. Please retry.';
const number = (value: number | null | undefined) => value == null || !Number.isFinite(value)
  ? 'Unavailable' : value.toLocaleString('en-IN', { maximumFractionDigits: 2 });
const percentage = (value: number | null | undefined, signed = false) => value == null || !Number.isFinite(value)
  ? 'Unavailable' : `${signed && value > 0 ? '+' : ''}${number(value)}%`;

function timestamp(value?: string | null) {
  if (!value) return 'Unavailable';
  const text = value.trim();
  const date = new Date(text);
  if (!text || text === '0' || !Number.isFinite(date.getTime()) || date.getTime() <= 0 || date.getUTCFullYear() === 1970) return 'Unavailable';
  if (/^\d{4}-\d{2}-\d{2}$/.test(text)) return date.toISOString().slice(0, 10) === text ? `${text} (source date)` : 'Unavailable';
  return `${date.toLocaleString('en-IN', { timeZone: 'Asia/Kolkata', dateStyle: 'medium', timeStyle: 'short' })} IST`;
}

function quarterLabel(value: string) {
  return new Date(`${value}T00:00:00Z`).toLocaleDateString('en-IN', { month: 'short', year: 'numeric', timeZone: 'UTC' });
}

function sourceUrl(value: string | null) {
  if (!value) return null;
  try {
    const url = new URL(value);
    return url.protocol === 'https:' && !url.username && !url.password ? url.href : null;
  } catch { return null; }
}

function BrokerBar({ connection, error, callbackStatus, busy, clock, login, disconnect, refresh }: {
  connection: BrokerConnection | null; error: string; callbackStatus: string | null; busy: boolean; clock: number;
  login: () => void; disconnect: () => void; refresh: () => void;
}) {
  const expired = !!connection?.expiresAt && new Date(connection.expiresAt).getTime() <= clock;
  const connected = connection?.status === 'connected' && !expired;
  const checking = !connection && !error;
  const rawFailure = error || connection?.lastError || (callbackStatus === 'error' ? 'Broker login failed. Retry the official login flow.' : '');
  const failure = expired && /^(?:Broker )?session expired[.;, ]/i.test(rawFailure) ? '' : rawFailure;
  const status = checking ? 'Checking connection' : expired ? 'Session expired' : connected ? 'Connected' : 'Not connected';
  return <section className="options-broker" aria-label="Broker connection">
    <div className="options-connection-bar">
      <div className="options-connection-identity">
        <strong>Zerodha</strong>
        <span className={`options-status ${connected ? 'is-connected' : checking ? 'is-pending' : 'is-attention'}`} role="status">
          <span className="options-status-dot" aria-hidden="true" />{status}
        </span>
        {connected && connection?.brokerUserId && <span className="options-account">Account {connection.brokerUserId}</span>}
        {connected && connection?.expiresAt && <span className="options-expiry">Expires {timestamp(connection.expiresAt)}</span>}
      </div>
      <div className="options-connection-actions">
        <button className="btn btn-secondary options-button-subtle" disabled={busy || !connection?.configured} onClick={login}>
          <ExternalLink size={14} aria-hidden="true" /> {busy ? 'Working...' : connected || expired ? 'Re-login' : 'Connect Zerodha'}
        </button>
        <button className="btn btn-secondary options-icon-button" disabled={busy} onClick={refresh} aria-label="Refresh connection" title="Refresh connection">
          <RefreshCw size={15} aria-hidden="true" />
        </button>
        <details className="options-connection-details">
          <summary>Connection details</summary>
          <div className="options-connection-panel">
            <dl className="options-facts">
              <div><dt>Login</dt><dd>{timestamp(connection?.loginAt)}</dd></div>
              <div><dt>Session expiry</dt><dd>{timestamp(connection?.expiresAt)}</dd></div>
            </dl>
            <p>Application sign-in is separate from Zerodha login.</p>
            {connected && <button className="btn btn-secondary" disabled={busy} onClick={disconnect}>Disconnect Zerodha</button>}
          </div>
        </details>
      </div>
    </div>
    {!checking && !connected && <p className="options-login-required">
      <AlertCircle size={15} aria-hidden="true" />
      {connection && !connection.configured ? 'Broker setup required on the server.' : expired ? 'Re-login to reconnect Zerodha.' : 'Connect using the official Zerodha login.'}
    </p>}
    {failure && <p role="alert" className="options-error">{failure}</p>}
  </section>;
}

function Growth({ metric, total, aggregate = false, showAmounts = false }: {
  metric: FundamentalGrowth; total: number; aggregate?: boolean; showAmounts?: boolean;
}) {
  const value = metric.value;
  return <span className={value == null ? 'options-muted' : value > 0 ? 'options-growth-positive' : value < 0 ? 'options-growth-negative' : undefined}>
    {percentage(value, true)}
    {aggregate && <small>{metric.comparable} / {total} comparable</small>}
    {metric.negativeBases > 0 && <small className="options-loss-base">Loss base{aggregate ? `: ${metric.negativeBases}` : ''}</small>}
    {showAmounts && (metric.currentValue != null || metric.previousValue != null) && <>
      <small>Current: {metric.currentValue == null ? 'Unavailable' : `₹${number(metric.currentValue / 1e7)} Cr`}</small>
      <small>Year-ago: {metric.previousValue == null ? 'Unavailable' : `₹${number(metric.previousValue / 1e7)} Cr`}</small>
    </>}
  </span>;
}

function Fundamentals({ data }: { data: IndexFundamentals }) {
  const [expanded, setExpanded] = useState(false);
  const s = data.summary;
  return <div className="options-fundamentals">
    {data.warnings.length > 0 && <ul className="options-data-warnings" aria-label="Fundamentals data status">
      {data.warnings.map(warning => <li key={warning}>{warning}</li>)}
    </ul>}
    {data.membershipError && <p role="alert" className="options-error">{data.membershipError}</p>}
    <div className="options-table-scroll" role="region" aria-label="Index fundamentals results" tabIndex={0}>
      <table className="options-results">
        <caption className="sr-only">Year-on-year results for {quarterLabel(data.quarterEnd)}</caption>
        <thead><tr>
          <th scope="col">Index</th><th scope="col">Reported</th><th scope="col">% reported</th>
          <th scope="col">Sales</th><th scope="col">Op. profit</th><th scope="col">PAT</th>
          <th scope="col">Median EPS</th><th scope="col">% growing</th>
        </tr></thead>
        <tbody>
          <tr className="options-index-summary">
            <th scope="row"><button type="button" className="options-expand" disabled={!data.companies.length}
              aria-expanded={expanded} aria-controls="options-fundamental-companies" onClick={() => setExpanded(value => !value)}>
              {expanded ? <ChevronDown size={16} aria-hidden="true" /> : <ChevronRight size={16} aria-hidden="true" />}
              {data.indexCode === 'NIFTY50' ? 'Nifty 50' : 'Sensex'}
            </button></th>
            <td>{s.total ? `${s.reported} / ${s.total}` : 'Unavailable'}</td><td>{percentage(s.reportedPct)}</td>
            <td><Growth metric={s.sales} total={s.total} aggregate /></td>
            <td><Growth metric={s.operatingProfit} total={s.total} aggregate /></td>
            <td><Growth metric={s.pat} total={s.total} aggregate showAmounts /></td>
            <td><Growth metric={s.eps} total={s.total} aggregate /></td>
            <td>{percentage(s.growingPct)}{s.total > 0 && <small>{s.growing} / {s.total} stocks</small>}
              {s.growthUnknown > 0 && <small>{s.growthUnknown} unknown</small>}</td>
          </tr>
        </tbody>
      </table>
      <div id="options-fundamental-companies" hidden={!expanded}>
        <table className="options-results options-company-results">
          <caption className="sr-only">All constituents of {data.indexCode}, including companies without reported results</caption>
          <thead><tr><th scope="col">Company</th><th scope="col">Reported on</th><th scope="col">Sales</th>
            <th scope="col">Op. profit</th><th scope="col">PAT</th><th scope="col">EPS</th><th scope="col">Mkt cap</th></tr></thead>
          <tbody>{data.companies.map(company => {
            const url = sourceUrl(company.sourceUrl);
            return <tr key={company.isin}>
              <th scope="row">
                {url ? <a href={url} target="_blank" rel="noopener noreferrer">{company.companyName}</a> : company.companyName}
                <small>{company.symbol || company.isin}{company.reportingBasis ? ` / ${company.reportingBasis}` : ''}</small>
                {company.status !== 'reported' && <small>{company.status === 'unmapped' ? 'Catalogue mapping unavailable' : 'Not reported'}</small>}
              </th>
              <td>{timestamp(company.reportedAt)}</td>
              <td><Growth metric={company.sales} total={s.total} /></td>
              <td><Growth metric={company.operatingProfit} total={s.total} /></td>
              <td><Growth metric={company.pat} total={s.total} showAmounts /></td>
              <td><Growth metric={company.eps} total={s.total} /></td>
              <td>{company.marketCap == null ? 'Unavailable' : `₹${number(company.marketCap / 1e7)} Cr`}
                {company.marketCap != null && <small>As of {timestamp(company.marketCapAsOf)}</small>}</td>
            </tr>;
          })}</tbody>
        </table>
      </div>
    </div>
    <p className="options-provenance">Current membership captured: {timestamp(data.membershipCapturedAt)}.
      {' '}The same member list is used for past quarters. Market caps are dated latest snapshots, not quarter-end values.</p>
    {data.refresh && <p className="options-provenance" role="status">
      Nightly refresh: {data.refresh.enabled ? `weekdays at ${String(data.refresh.hourIst).padStart(2, '0')}:00 IST` : 'disabled'}.
      {' '}Latest run: {data.refresh.status === 'not-run' ? 'awaiting first verified refresh' : data.refresh.status}.
      {' '}Last successful check: {timestamp(data.refresh.lastSuccessfulAt)}.
      {data.refresh.status === 'failed' && ' Earlier captures are retained; the latest refresh did not complete successfully.'}
    </p>}
    {data.membershipSources.map(url => {
      const safe = sourceUrl(url);
      return safe ? <a className="options-source" href={safe} key={url} target="_blank" rel="noopener noreferrer">Membership source <ExternalLink size={12} aria-hidden="true" /></a> : null;
    })}
    <details className="options-methodology">
      <summary>Calculation methodology</summary>
      <p>All growth columns compare {quarterLabel(data.quarterEnd)} with {quarterLabel(data.comparisonQuarterEnd)}.
        Sales, operating profit and PAT summary growth compare sums of matched companies, not averages of their growth rates.
        EPS summary is median company EPS growth, not official index EPS. Each metric shows its own comparable coverage.</p>
      <p>YoY change is (current minus prior) / absolute prior × 100. A zero or missing base is unavailable;
        negative bases are labelled, and turnaround percentages need care. Only matching reporting bases and sources are compared.</p>
      <p>PAT is reported profit after tax, not adjusted earnings. Exceptional items, losses and corporate actions can materially
        change the total. Current and year-ago amounts are shown so the percentage can be reconciled.</p>
      <p>% growing counts companies with positive PAT greater than year-ago PAT, divided by every constituent.
        Missing comparisons are unknown, not declining. Not reported means no sourced result for the selected quarter is stored;
        unavailable does not mean zero. Reported dates are shown only when supplied for that financial quarter.</p>
    </details>
  </div>;
}

export default function OptionsPage() {
  const [search, setSearch] = useSearchParams();
  const [tab, setTab] = useState('market');
  const [indexCode, setIndexCode] = useState<IndexCode>('NIFTY50');
  const [quarter, setQuarter] = useState('');
  const [data, setData] = useState<IndexFundamentals | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [dataRevision, setDataRevision] = useState(0);
  const [connection, setConnection] = useState<BrokerConnection | null>(null);
  const [connectionError, setConnectionError] = useState('');
  const [connectionBusy, setConnectionBusy] = useState(false);
  const [connectionRevision, setConnectionRevision] = useState(0);
  const [clock, setClock] = useState(() => Date.now());
  const callbackStatus = search.get('connection');
  const chainConnected = connection?.configured && connection.status === 'connected' && !!connection.expiresAt
    && Date.parse(connection.expiresAt) > clock;
  const session = chainConnected ? `${connection.brokerUserId}:${connection.loginAt}:${connection.expiresAt}` : '';
  const canFetch = !!session && !connectionError && !connectionBusy;
  const { current, fetchMarket } = useOptionsWorkspace(indexCode, session, () => {
    setConnection(value => value && { configured: value.configured, status: 'disconnected' });
  });
  const market = current.result?.market;
  const levels = market?.levels ?? current.result?.levels;
  const captureTime = instant(market?.cutoff ?? levels?.spotObservedAt);
  const showMarketError = current.marketError && (tab === 'market'
    || !Object.values(current.runs ?? {}).some(run => run.error === current.marketError));
  const calculations = current.result && <OptionsChain key={indexCode} result={current.result} />;
  const visibleData = data?.indexCode === indexCode && (!quarter || data.quarterEnd === quarter) ? data : null;

  useEffect(() => {
    const expires = Date.parse(connection?.expiresAt ?? '');
    if (!Number.isFinite(expires) || expires <= clock) return;
    const timer = setTimeout(() => setClock(Date.now()), Math.min(expires - Date.now(), 2_147_483_647));
    return () => clearTimeout(timer);
  }, [connection?.expiresAt, clock]);
  useEffect(() => {
    let active = true;
    fetchOptionsConnection().then(value => { if (active) { setClock(Date.now()); setConnection(value); setConnectionError(''); } })
      .catch(error => { if (active) setConnectionError(message(error)); });
    return () => { active = false; };
  }, [connectionRevision]);
  useEffect(() => {
    let active = true;
    fetchIndexFundamentals(indexCode, quarter || undefined)
      .then(value => { if (active) { setData(value); setError(''); setLoading(false); } })
      .catch(error => { if (active) { setError(message(error)); setLoading(false); } });
    return () => { active = false; };
  }, [indexCode, quarter, dataRevision]);

  async function login() {
    setConnectionBusy(true);
    setConnectionError('');
    try {
      const { loginUrl } = await startOptionsLogin();
      const url = new URL(loginUrl);
      if (url.protocol !== 'https:' || url.hostname !== 'kite.zerodha.com' || url.username || url.password) {
        throw new Error('The server did not return an official HTTPS Zerodha login URL.');
      }
      window.location.assign(url.href);
    } catch (error) { setConnectionError(message(error)); }
    finally { setConnectionBusy(false); }
  }
  async function disconnect() {
    setConnectionBusy(true);
    try { await disconnectOptions(); setConnection(null); setConnectionRevision(value => value + 1); }
    catch (error) { setConnectionError(message(error)); }
    finally { setConnectionBusy(false); }
  }
  function changeSelection(nextIndex: IndexCode, nextQuarter: string) {
    setIndexCode(nextIndex); setQuarter(nextQuarter); setData(null); setLoading(true); setError('');
  }
  return <main className="page options-page">
    <header className="options-header">
      <NavLink to="/india" className="back-link"><ChevronLeft size={16} aria-hidden="true" /> Indian Market</NavLink>
      <h1>Index Options</h1>
    </header>
    <BrokerBar connection={connection} error={connectionError} callbackStatus={callbackStatus} busy={connectionBusy} clock={clock}
      login={login} disconnect={disconnect} refresh={() => {
        setConnectionRevision(value => value + 1);
        if (callbackStatus) { const next = new URLSearchParams(search); next.delete('connection'); setSearch(next, { replace: true }); }
      }} />
    <div className="options-selectors options-index-selector">
      <label>Index<select value={indexCode} onChange={event => {
        if (event.target.value === 'NIFTY50' || event.target.value === 'SENSEX') changeSelection(event.target.value, quarter);
      }}><option value="NIFTY50">NIFTY50</option><option value="SENSEX">SENSEX</option></select></label>
    </div>
    <div role="tablist" aria-label="Index options" className="options-tabs">
      {['market', 'analysis'].map(value =>
        <button key={value} role="tab" type="button" id={`tab-${value}`} aria-controls={`panel-${value}`}
          aria-selected={tab === value} tabIndex={tab === value ? 0 : -1} onClick={() => setTab(value)}
          onKeyDown={event => {
            if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
            event.preventDefault();
            const next = event.key === 'Home' ? 'market' : event.key === 'End' ? 'analysis' : value === 'market' ? 'analysis' : 'market';
            setTab(next);
            document.getElementById(`tab-${next}`)?.focus();
          }}>{value === 'market' ? 'Market Data' : 'AI Analysis'}</button>)}
    </div>
    <div className="options-capture">
      <div role="status">
        {levels ? <>
          <strong>{indexCode} · {levels.fromDailyClose ? 'Daily close' : 'Spot'} {format(levels.spot)}</strong> · {levels.basis === 'live' ? 'Market-hours quote' : 'Last-session reference'}
          <small>Last successful market data: {captureTime} · {levels.fromDailyClose ? 'Session close' : 'Spot observed'} {instant(levels.spotObservedAt)}</small>
          {market?.dayTarget && <small>Day target at capture: {market.dayLabel} · {instant(market.dayTarget)}</small>}
        </> : !chainConnected ? 'Connect or re-login to Zerodha for fresh data. Saved AI history is still available.'
          : 'No market data fetched yet. Results stay in page memory only.'}
      </div>
      <div className="options-capture-actions">
        <button className="btn btn-secondary" type="button" aria-controls="options-technicals-heading" onClick={() => {
          setTab('market');
          requestAnimationFrame(() => {
            const heading = document.getElementById('options-technicals-heading');
            heading?.focus({ preventScroll: true });
            heading?.scrollIntoView({ block: 'start' });
          });
        }}>View Technicals</button>
        {tab === 'market' && <button className="btn btn-secondary" type="button" onClick={() => fetchMarket()}
        disabled={!canFetch || current.refreshing}>
        <RefreshCw size={14} className={current.refreshing ? 'options-spin' : undefined} aria-hidden="true" />
        {current.refreshing ? 'Refreshing…' : 'Refresh levels & market data'}
        </button>}
      </div>
    </div>
    {showMarketError && <p role="alert" className="options-error">Market data not updated: {current.marketError}</p>}
    <div role="tabpanel" id="panel-market" aria-labelledby="tab-market" hidden={tab !== 'market'}>
      <section className="options-fundamentals-section" aria-labelledby="options-fundamentals-heading">
        <div className="options-section-heading">
          <h2 id="options-fundamentals-heading">Fundamentals</h2>
          <div className="options-selectors">
            <label>Quarter<select value={quarter || visibleData?.quarterEnd || ''} disabled={loading || !visibleData}
              onChange={event => changeSelection(indexCode, event.target.value)}>
              {!visibleData && <option value={quarter}>{quarter ? quarterLabel(quarter) : 'Latest completed quarter'}</option>}
              {visibleData?.quarters.map(value => <option value={value} key={value}>{quarterLabel(value)}</option>)}
            </select></label>
          </div>
        </div>
        {loading && <p className="options-loading" role="status"><LoaderCircle size={16} className="options-spin" aria-hidden="true" /> Loading fundamentals...</p>}
        {error && <div role="alert" className="options-error">{error}
          <button type="button" className="btn btn-secondary" onClick={() => {
            setData(null); setError(''); setLoading(true); setDataRevision(value => value + 1);
          }}>Retry fundamentals</button>
        </div>}
        {!loading && !error && visibleData && <Fundamentals key={`${indexCode}:${quarter}`} data={visibleData} />}
      </section>
      <section className="options-technicals-section" aria-labelledby="options-technicals-heading">
        <h2 id="options-technicals-heading" tabIndex={-1}>Technicals</h2>
        {!calculations ? <p className="options-muted">
          {canFetch ? 'Refresh levels & market data or run an analysis to calculate' : 'Connect to Zerodha to calculate'}
          {' '}support, resistance, volatility, ATM premiums and Greeks for {indexCode}.
        </p> : current.marketError || current.refreshing ? <details className="options-methodology" key={indexCode}>
          <summary>Previous Zerodha calculations · {captureTime} · {current.refreshing ? 'refreshing' : 'refresh failed'}</summary>
          {calculations}
        </details> : <>
          <p className="options-provenance">Latest Zerodha calculations · {captureTime}</p>
          {calculations}
        </>}
        <OptionsTechnicals indexCode={indexCode} visible={tab === 'market'} />
      </section>
    </div>
    <div role="tabpanel" id="panel-analysis" aria-labelledby="tab-analysis" hidden={tab !== 'analysis'}>
      {tab === 'analysis' && <OptionsAnalysis indexCode={indexCode} connected={canFetch} current={current} run={fetchMarket} />}
    </div>
  </main>;
}
