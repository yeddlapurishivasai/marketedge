import { useCallback, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import { fetchBrokers, type BrokerAccount } from '../brokersApi';
import { fetchExecution, selectExecution, setLive, type ExecutionView } from '../portfoliosApi';
import { scalpError, useScalpRead } from './useScalpRead';

function label(account: BrokerAccount) {
  return `${account.label} · ${account.broker} ${account.maskedId ?? ''}`;
}

export function PortfolioExecution({ id }: { id: string }) {
  const read = useCallback((signal: AbortSignal) => fetchExecution(id, signal), [id]);
  const execution = useScalpRead(read, 5000);
  const brokers = useScalpRead(fetchBrokers, 30000);
  const data = execution.data;
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const lock = useRef(false);
  async function submit(action: () => Promise<Response>) {
    if (lock.current) return;
    lock.current = true;
    setBusy(true);
    setError('');
    try { await action(); }
    catch (e) { setError(scalpError(e)); }
    finally { execution.refresh(); lock.current = false; setBusy(false); }
  }
  const accounts = brokers.data?.accounts ?? [];
  const permission = data?.approval;
  return <div className="scalp-stack">
    <section className="scalp-panel">
      <div className="scalp-row"><h3>My execution · NIFTY options</h3><Link to="/india/brokers">Broker Login</Link></div>
      <p className="scalp-warning">Real orders, not a simulation. Close remaining positions at your broker before market close.
        Check outstanding stops after selling. Neither a stop nor a target guarantees a fill.</p>
      {(error || execution.error || brokers.error) && <p className="error-box" role="alert">
        {error || execution.error || brokers.error} <button className="btn btn-outline" onClick={() => {
          setError(''); execution.refresh(); brokers.refresh();
        }}>Refresh</button>
      </p>}
      {!data && !execution.error && <p role="status">Checking execution status...</p>}
      {data && <>
        <div className="scalp-row">
          <strong role="status">{data.sessionDate} IST · {!permission ? 'Not started' : permission.revokedAt ? 'Stopped'
            : execution.error ? 'Status unavailable' : data.blocker ? 'Entries blocked' : 'Live entries enabled'}</strong>
          {permission && !permission.revokedAt && <button className="btn btn-danger" disabled={busy} onClick={() => {
            if (window.confirm('Stop new entries and Sahi target monitoring for today? Unfilled entries will be cancelled. Check open positions and outstanding exits at the broker.'))
              void submit(() => setLive(id, 'stop', permission.version));
          }}>Stop Live</button>}
        </div>
        {permission?.revokedAt && <p>Cancellation requested for pending entries. Verify fills below. Stop Live does not close positions.</p>}
        {data.blocker && <p>{data.blocker}</p>}
        <Selection key={data.selection?.version ?? 'new'} data={data} accounts={accounts} id={id}
          disabled={busy || !!execution.error || !!brokers.error} submit={submit} />
      </>}
    </section>
    {data && <section className="scalp-panel">
      <h3>My order history</h3>
      {!data.history.length && <p>No live orders recorded for this engine.</p>}
      {data.history.map(item => <article className="card portfolio-panel" key={`${item.accountId}:${item.signalAt}`}>
        <div className="scalp-row"><strong>{item.symbol} · {item.units} units</strong>
          <strong className={item.active && item.state !== 'Protected' ? 'scalp-warning' : undefined}>{item.state}</strong></div>
        <p>{new Date(item.signalAt).toLocaleString('en-IN', { timeZone: 'Asia/Kolkata' })} IST · {item.broker}</p>
        {item.orders.map(o => <p key={o.leg}>{o.leg === 'Child' && item.broker === 'sahi' ? 'Protective sell' : o.leg}: {o.status} · {o.filled} filled
          {o.averagePrice != null && ` at INR ${o.averagePrice}`}{o.cancelRequestedAt && ' · Cancel requested'}</p>)}
        {item.stop && <p>Stop: {item.stop.status} · {item.stop.units} units · trigger {item.stop.stopTrigger} · limit {item.stop.stopLimit}</p>}
        {item.broker === 'sahi' && item.stop?.targetTrigger != null && <p>Premium target: INR {item.stop.targetTrigger}</p>}
        {item.active && item.state !== 'Protected' && <p role="alert">Check your broker now. Order or protection not fully confirmed.</p>}
      </article>)}
    </section>}
  </div>;
}

function Selection({ data, accounts, id, disabled, submit }: {
  data: ExecutionView; accounts: BrokerAccount[]; id: string; disabled: boolean;
  submit: (action: () => Promise<Response>) => Promise<void>;
}) {
  const saved = data.selection;
  const [accountId, setAccount] = useState(saved?.accountId ?? '');
  const [lots, setLots] = useState(String(saved?.lots ?? 1));
  const account = accounts.find(a => a.id === accountId);
  const changed = saved?.accountId !== accountId || saved?.lots !== Number(lots);
  const locked = disabled || !!data.approval || data.history.some(h => h.active);
  const sahi = account?.broker === 'sahi';
  const target = sahi && !changed && data.targetPercent != null && data.targetPercent > 0 ? data.targetPercent : undefined;
  return <form onSubmit={e => {
    e.preventDefault();
    if (!locked && changed && account) void submit(() => selectExecution(id, account.id, Number(lots), saved?.version));
  }}>
    <fieldset className="portfolio-fields" disabled={locked}>
      <label className="portfolio-field">My account
        <select className="form-input" required value={accountId} onChange={e => setAccount(e.target.value)}>
          <option value="">Choose a verified broker account</option>
          {accounts.filter(a => a.maskedId).map(a => <option key={a.id} value={a.id}>{label(a)} · {a.status}</option>)}
        </select>
      </label>
      <label className="portfolio-field">Lots
        <input className="form-input" type="number" min={1} step={1} max={data.maxLots || undefined} required
          value={lots} onChange={e => setLots(e.target.value)} />
      </label>
      {changed && <button className="btn btn-outline" disabled={!account}>Save selection</button>}
    </fieldset>
    {account?.broker === 'zerodha' && data.stopPercent > 0 && data.limitOffset > 0 &&
      <p>Single GTT stop: {data.stopPercent}% below actual fill, limit INR {data.limitOffset} below trigger, rounded down to tick. Take profits manually.</p>}
    {sahi && <p>Sahi uses the option premium, not NIFTY spot. {target != null &&
      <>Stop {data.stopPercent}% below average fill, limit INR {data.limitOffset} below trigger. Take profit {target}% above average fill.
        The broker holds one DAY stop-limit. MarketEdge monitors the target while authorized and modifies that sell when a fresh bid covers the position.
        Target monitoring needs a running worker and connected broker.</>}</p>}
    {!data.approval && <button type="button" className="btn btn-danger"
      disabled={locked || changed || !saved || account?.status !== 'connected' || !!data.blocker || (sahi && !target)}
      onClick={() => {
        const terms = sahi ? ` Premium stop ${data.stopPercent}% and worker-monitored target ${target}%.` : '';
        if (saved && account && window.confirm(`Start real NIFTY orders today on ${label(account)} for ${saved.lots} lot(s)?${terms} Close any remaining positions at the broker before market close.`))
          void submit(() => setLive(id, 'start', saved.version, target));
      }}>Start Live</button>}
  </form>;
}
