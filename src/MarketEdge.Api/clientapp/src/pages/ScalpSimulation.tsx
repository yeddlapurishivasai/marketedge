import { useCallback, useRef, useState, type FormEvent } from 'react';
import { Link } from 'react-router-dom';
import { FlaskConical, Play } from 'lucide-react';
import type { Market } from '../api';
import type { PortfolioCatalog } from '../portfolioCatalogApi';
import { portfolioLink } from '../portfolioDisplay';
import { fetchSimulations, PortfolioApiError, startSimulation, type ScalpDashboard, type SimulationRequest } from '../portfoliosApi';
import { dailyTopics, exchangeDate, exchangeZone, initialChoice, isProcessing, selectedModel } from '../scalpingDisplay';
import { RunHistory } from './ScalpRun';
import { ReviewBudget, ScalpModelPicker } from './ScalpSettingsForm';
import { scalpError, useScalpRead } from './useScalpRead';

type SimulationInputs = Omit<SimulationRequest, 'requestId'>;

export function SimulationForm({ id, market, dashboard, catalog, disabled, today, submit, reset }: {
  id: string; market: Market; dashboard: ScalpDashboard; catalog: PortfolioCatalog; disabled: boolean; today: string;
  submit: (data: SimulationInputs, model: string) => void; reset: () => void;
}) {
  const { settings, defaultAccount } = dashboard;
  const [version] = useState(settings?.version);
  const [choice, setChoice] = useState(() => initialChoice(catalog.models, settings));
  const [date, setDate] = useState('');
  const [cap, setCap] = useState('');
  const [authorized, setAuthorized] = useState(false);
  const [sendTo, setSendTo] = useState('');
  const model = selectedModel(catalog.models, choice);
  const { destinations, canSend, topics } = dailyTopics(catalog, settings);
  const bindings = JSON.stringify(topics);
  const sendTelegram = canSend && sendTo === bindings;
  const stale = version !== settings?.version;
  const locked = disabled || stale || !settings || !model || !date || (!!cap && !authorized);

  function run(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (locked || !model || !settings) return;
    submit({ date, version: settings.version, ...choice, budgetUsd: authorized && cap ? Number(cap) : null,
      sendTelegram, ...(sendTelegram && { topics }) }, model.name);
  }

  return <form className="scalp-panel" onSubmit={run}>
    <h3><FlaskConical size={17} />Rehearse a trading day</h3>
    <p>The daily worker processes candles at accelerated speed and waits for each setup review before advancing. Daily balances and settings stay unchanged.</p>
    {market === 'india' ? <p>Recorded data first; otherwise one-minute candle approximation using your “Use for data” account:{' '}
      {defaultAccount ? <strong>{defaultAccount} · Connected</strong>
        : <Link to="/india/brokers">Choose or connect a default data account</Link>}.
      {' '}When the original contract is available, option prices are estimated from its historical minutes. Missing prices stay unavailable.</p>
      : <p>Recorded data first, otherwise QQQ minutes from Alpaca when configured or Yahoo when enabled. Simulated fills use completed bars, not option prices.</p>}
    {!settings && <p role="status"><Link to={portfolioLink(market, id, 'settings')}>Save daily settings</Link> before running a simulation.</p>}
    {stale && <p role="alert">Daily settings changed. <button type="button" className="btn btn-outline btn-sm" onClick={reset}>
      Reset to saved settings</button></p>}
    <fieldset className="portfolio-fields scalp-fields" disabled={disabled || !settings || stale}>
      <label className="portfolio-field">
        <span className="form-label">Trading date ({exchangeZone[market]})</span>
        <input className="form-input" type="date" max={today} value={date} required onChange={event => {
          setDate(event.target.value); setAuthorized(false); setSendTo('');
        }} />
        <small>Completed sessions only. Today is eligible after verified close.</small>
      </label>
      <ScalpModelPicker models={catalog.models} choice={choice} change={next => {
        setChoice(next); setCap(''); setAuthorized(false); setSendTo('');
      }} />
      {settings && choice.modelId !== settings.modelId && <p className="portfolio-field-wide">
        One-run model override. Other models’ recorded reviews cannot be reused.</p>}
      <ReviewBudget key={choice.modelId + choice.modelVersion} label="Optional fresh review cap" required={false}
        onChange={value => { setCap(value); setAuthorized(false); }} />
      <div>
        <label className="scalp-check"><input type="checkbox" checked={authorized} disabled={!model || !(Number(cap) > 0)}
          onChange={e => setAuthorized(e.target.checked)} />Authorize new {model?.name} reviews{cap && ` up to USD ${cap}`} for this run</label>
        <small>Separate from the daily budget. Leave blank for recorded decisions only; unmatched reviews are blocked.</small>
      </div>
      <div className="portfolio-field-wide">
        <label className="scalp-check"><input type="checkbox" checked={sendTelegram} disabled={!canSend}
          onChange={e => setSendTo(e.target.checked ? bindings : '')} />Send simulation messages to daily topics</label>
        <p>{destinations.length ? destinations.map(d => `${d.name} · thread ${d.messageThreadId}`).join(' / ') : 'No verified daily topics.'}
          {!canSend && <> <Link to={portfolioLink(market, id, 'settings')}>Check daily subscriptions</Link></>}</p>
        <small>{sendTelegram ? 'Real Telegram posts will be labeled SIMULATION – NOT A LIVE CALL.' : 'Preview only. Playback never sends messages.'}</small>
      </div>
    </fieldset>
    <div className="portfolio-actions">
      <button type="submit" className="btn btn-primary" disabled={locked}><Play size={15} />Run simulation</button>
      <button type="button" className="btn btn-outline" disabled={disabled} onClick={reset}>Reset</button>
    </div>
  </form>;
}

// Persist only the unresolved request ID, never a cost authorization or a Telegram choice.
function unresolved(id: string, value?: string) {
  const key = `scalping:submission:${id}`;
  try {
    if (value === '') sessionStorage.removeItem(key);
    else if (value) sessionStorage.setItem(key, value);
    return sessionStorage.getItem(key);
  } catch {
    return null;
  }
}

export function ScalpSimulation({ id, market, dashboard, catalog, disabled, archived, refreshVersion }: {
  id: string; market: Market; dashboard: ScalpDashboard; catalog?: PortfolioCatalog; disabled: boolean;
  archived: boolean; refreshVersion: number;
}) {
  const read = useCallback((signal: AbortSignal) => fetchSimulations(id, signal), [id]);
  const [busy, setBusy] = useState(false);
  const working = useRef(false);
  const history = useScalpRead(read, 3000, refreshVersion, busy);
  const rows = history.data ?? [];
  const [error, setError] = useState('');
  const [draft, setDraft] = useState(0);
  const [accepted, setAccepted] = useState<{ id: string; previous: typeof history.data }>();
  const [uncertain, setUncertain] = useState(() => !!unresolved(id));
  const [retry, setRetry] = useState<SimulationRequest>();
  const active = rows.some(run => isProcessing(run.status));
  const awaiting = accepted && history.data === accepted.previous;
  const locked = busy || disabled || archived || active || awaiting || !!history.error || !history.data;
  const reset = () => { setDraft(n => n + 1); setError(''); };

  async function request(data: SimulationRequest, model: string) {
    if (working.current || locked) return;
    const rerun = rows.some(run => run.date === data.date);
    const warning = retry ? 'Retry the identical request? If it was not received this will start it.'
      : rerun ? 'Start a separate run for this date?' : 'Start this simulation?';
    if (!window.confirm(`${warning}\n${data.date} · ${model}\n`
      + (data.budgetUsd ? `Fresh reviews up to USD ${data.budgetUsd}.` : 'No new paid reviews.')
      + (data.sendTelegram ? ' Real messages will be sent to the listed daily topics.' : ' No Telegram delivery.'))) return;
    working.current = true;
    setBusy(true);
    setError('');
    unresolved(id, data.requestId);
    try {
      const result = await startSimulation(id, data);
      if (!result.id) throw new Error('Missing simulation receipt.');
      unresolved(id, '');
      setAccepted({ id: result.id, previous: history.data });
      setUncertain(false);
      setRetry(undefined);
      reset();
    } catch (e) {
      const rejected = e instanceof PortfolioApiError && [400, 401, 403, 404, 409, 412, 422].includes(e.status);
      if (rejected && !retry) unresolved(id, '');
      else {
        setUncertain(true);
        setRetry(data);
      }
      setError(scalpError(e));
    } finally {
      working.current = false;
      setBusy(false);
      history.refresh();
    }
  }

  const retryModel = retry && catalog && selectedModel(catalog.models, retry);
  const currentTopics = catalog && dailyTopics(catalog, dashboard.settings).topics;
  const canRetry = retryModel && retry.version === dashboard.settings?.version &&
    (!retry.sendTelegram || (currentTopics && JSON.stringify(currentTopics) === JSON.stringify(retry.topics)));
  return <>
    {!archived && catalog && <SimulationForm key={draft} id={id} market={market} dashboard={dashboard} catalog={catalog}
      today={exchangeDate(market, history.asOf ?? new Date())} disabled={locked || uncertain} reset={reset}
      submit={(data, model) => void request({ ...data, requestId: crypto.randomUUID() }, model)} />}
    {(busy || awaiting) && <p role="status">{busy ? 'Submitting simulation…' : 'Simulation accepted. Refreshing history…'}</p>}
    {active && <p role="status">A simulation is already queued or running. New runs are disabled until it finishes.</p>}
    {error && <div className="error-box" role="alert">{error}</div>}
    {uncertain && !archived && <div className="scalp-panel" role="alert">
      <p>A submission may have succeeded. Check the latest runs before authorizing more reviews or messages.</p>
      <div className="portfolio-actions">
        {retry && canRetry && <button type="button" className="btn btn-outline" disabled={locked}
          onClick={() => void request(retry, retryModel.name)}>Retry identical request</button>}
        <button type="button" className="btn btn-outline" disabled={locked} onClick={() => {
          if (!window.confirm('Have you checked the run list? A new submission could duplicate costs or delivery.')) return;
          unresolved(id, ''); setRetry(undefined); setUncertain(false); reset();
        }}>I checked the runs · reset form</button>
      </div>
    </div>}
    {history.error && <div className="error-box" role="alert">{history.error}{' '}
      <button type="button" className="btn btn-outline btn-sm" onClick={history.refresh}>Retry read</button></div>}
    {!history.data && !history.error && <p role="status">Loading simulations…</p>}
    {history.data && !awaiting && <RunHistory key={accepted?.id} id={id} market={market} rows={rows.slice(0, 10)} simulation refreshVersion={refreshVersion} />}
  </>;
}
