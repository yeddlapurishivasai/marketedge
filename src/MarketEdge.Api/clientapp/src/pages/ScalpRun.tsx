import { useCallback, useEffect, useMemo, useState } from 'react';
import { Activity, Pause, Play, StepBack, StepForward } from 'lucide-react';
import type { Market } from '../api';
import { displayNumber, displayTime, moneyFormatter, pnlTone } from '../portfolioDisplay';
import { fetchScalpRun, type ScalpEvent, type ScalpRunSummary, type ScalpRunView } from '../portfoliosApi';
import { exchangeTime, exchangeZone, isProcessing, playbackFrames, visibleRun } from '../scalpingDisplay';
import { ScalpChart } from './ScalpChart';
import { useScalpRead } from './useScalpRead';

const inr = moneyFormatter('INR');
const points = (value: number) => `${value > 0 ? '+' : ''}${displayNumber(value)} pts`;

function Timeline({ events, market, simulation }: { events: ScalpEvent[]; market: Market; simulation: boolean }) {
  const india = market === 'india';
  return <section className="scalp-panel">
    <h3><Activity size={17} />Decision &amp; trade timeline · {exchangeZone[market]}</h3>
    {!events.length && <p>No decisions recorded at this point.</p>}
    <ol className="scalp-timeline">
      {events.map((event, index) => <li key={index}>
        <time dateTime={event.at}>{exchangeTime(market, event.at)}</time>
        <div>
          <div className="scalp-facts">
            <strong className={`scalp-tag is-${event.kind}`}>{event.kind.replaceAll('_', ' ')}</strong>
            {event.side && <strong>{event.side}</strong>}
            {event.price != null && <span>{event.kind === 'setup' ? 'Reference' : india ? 'NIFTY' : 'QQQ'} {displayNumber(event.price)}</span>}
            {event.stop != null && <span>SL {displayNumber(event.stop)}</span>}
            {event.target != null && <span>Target {displayNumber(event.target)}</span>}
            {event.points != null && <span className={`portfolio-pnl is-${pnlTone(event.points)}`}>{points(event.points)}</span>}
          </div>
          <p>{event.detail}</p>
          {event.notReviewed && <small>Not sent for review · {event.notReviewed}</small>}
          {event.kind === 'entry' && event.observedAt && <small>Modeled open · confirmed at {exchangeTime(market, event.observedAt)} {exchangeZone[market]}</small>}
          {event.kind === 'review' && event.reused != null && <small>{event.reused ? 'Recorded review' : 'Fresh review'}</small>}
          {india && event.premium && <div className="scalp-facts">
            <strong>{event.premium.strike} {event.premium.right} · {event.premium.expiry}</strong>
            <span>{event.premium.units} units</span>
            <span>Option entry {inr(event.premium.entry)}</span>
            {event.kind !== 'entry' && <span>Option exit {event.premium.exit == null ? 'unavailable' : inr(event.premium.exit)}</span>}
            <span>{event.premium.basis === 'depth' ? 'Bid/ask' : `Candle estimate · ${event.premium.basis}`}</span>
          </div>}
          {india && <div className="scalp-facts">
            {event.gross != null && <span>Gross {inr(event.gross)}</span>}
            {event.net != null && event.gross != null && <span>Est. fees {inr(event.gross - event.net)}</span>}
            {event.net != null && <span>Est. net {inr(event.net)}</span>}
            {event.cash != null && <span>Cash {inr(event.cash)}</span>}
          </div>}
          {event.message && <details>
            <summary>Telegram preview · {simulation ? 'Simulation' : 'Paper'}</summary>
            <pre>{event.message.split('**').map((part, i) => i % 2 ? <strong key={i}>{part}</strong> : part)}</pre>
          </details>}
        </div>
      </li>)}
    </ol>
  </section>;
}

function RunStats({ market, view, prefix, latest, simulation }: {
  market: Market; view: ScalpRunView; prefix: ReturnType<typeof visibleRun>; latest: boolean; simulation: boolean;
}) {
  const { run, lossLimit, profitLimit } = view;
  const { open } = prefix;
  const realized = latest ? run.points : prefix.points;
  const cash = latest ? view.cash : prefix.cash;
  const india = market === 'india';
  const partial = run.priced < run.entries || run.unsettled > 0;
  const estimated = prefix.events.some(e => e.premium && e.premium.basis !== 'depth');
  return <>
    <dl className="scalp-stats">
      <div><dt>{india ? 'NIFTY' : 'QQQ'} realized</dt>
        <dd className={`portfolio-pnl is-${pnlTone(realized)}`}>{points(realized)}</dd></div>
      <div><dt>Entries</dt><dd>{latest ? run.entries : prefix.entries} / 5</dd></div>
      <div><dt>Daily point limits</dt><dd>{prefix.bars.length && lossLimit && profitLimit
        ? `${displayNumber(-Math.abs(lossLimit))} / +${displayNumber(profitLimit)}` : '—'}</dd></div>
      {latest && run.model && <div><dt>{simulation ? 'Simulation' : 'Daily'} review budget used · USD</dt><dd>{displayNumber(run.spentUsd)}</dd></div>}
      {india && <>
        <div><dt>{simulation ? 'Mock cash' : 'Paper cash'}</dt><dd>{inr(cash)}</dd></div>
        {latest && <>
          <div><dt>Options priced</dt><dd>{run.priced} / {run.entries}</dd></div>
          <div><dt>{estimated && 'Est. '}Gross INR{partial && ' · partial'}</dt><dd>{inr(run.gross ?? prefix.knownGross)}</dd></div>
          <div><dt>Est. net INR{(partial || (run.net == null && prefix.knownNet != null)) && ' · partial'}</dt>
            <dd>{inr(run.net ?? prefix.knownNet)}</dd></div>
        </>}
      </>}
    </dl>
    {india && estimated && <p>Option prices use historical one-minute candles, not executable quotes. Entries and opening gaps use the open; other exits use the exit minute’s close.</p>}
    {open && <div className="scalp-highlight">
      <strong>Open {open.side} · {displayNumber(open.price)}</strong>
      <span>Stop {displayNumber(open.stop)}</span>
      <span>Target {displayNumber(open.target)}</span>
    </div>}
    {latest && india && run.entries > 0 && <p>
      {run.entries - run.priced} without a priced exit · {run.unsettled} pending settlement.
      {run.unsettled > 0 && <strong> Premium debit reserved until reconciliation.</strong>}
      {run.net == null && ' Net unavailable where quotes or charges are missing.'}
    </p>}
  </>;
}

export function ScalpRun({ market, view, simulation = false }: { market: Market; view: ScalpRunView; simulation?: boolean }) {
  const { run } = view;
  const [cursor, setCursor] = useState<number | null>(null);
  const [playing, setPlaying] = useState(false);
  const [speed, setSpeed] = useState(8);
  const frames = useMemo(() => playbackFrames(view), [view]);
  const last = frames.length - 1;
  const index = Math.min(cursor ?? last, last);
  const latest = index === last;
  const frame = frames[index];
  const prefix = useMemo(() => visibleRun(view, frame), [view, frame]);
  const processing = isProcessing(run.status);
  const setups = prefix.events.filter(e => e.kind === 'setup').length;
  const ineligible = prefix.events.filter(e => e.kind === 'setup' && e.notReviewed).length;
  const reviews = prefix.events.filter(e => e.kind === 'review' && e.reused != null).length;
  const approvals = prefix.events.filter(e => e.decision === 'approved').length;
  const rejections = prefix.events.filter(e => e.decision === 'rejected').length;
  const failed = prefix.events.filter(e => e.decision === 'failed').length;
  const expired = prefix.events.filter(e => e.decision === 'expired').length;
  const blocked = prefix.events.filter(e => e.decision === 'blocked').length;
  const warnings = failed > 0 || !!run.error || prefix.events.some(e => e.kind === 'alert');
  const lastEvent = prefix.events.at(-1);
  const reviewing = latest && run.status === 'running' && lastEvent?.kind === 'setup' && !lastEvent.notReviewed;
  const clock = frame && `${exchangeTime(market, frame.at)} ${exchangeZone[market]}`;
  const canPlay = simulation && last > 0;
  useEffect(() => {
    if (!playing || latest) return;
    const timer = window.setTimeout(() => {
      if (index + 1 >= last) {
        setCursor(null);
        setPlaying(false);
      } else setCursor(index + 1);
    }, 1000 / speed);
    return () => window.clearTimeout(timer);
  }, [playing, latest, last, index, speed]);
  function seek(value: number) {
    setPlaying(false);
    setCursor(value < last ? value : null);
  }
  return <section className="scalp-stack" aria-label={simulation ? 'Simulation results' : 'Daily results'}>
    <div className="scalp-panel">
      <div className="scalp-row">
        <h3>{simulation ? 'Simulation' : 'Paper session'} · {run.date}</h3>
        {latest ? <span className={`run-state ${run.status === 'failed' || run.status === 'attention' ? 'is-failed'
          : processing ? 'is-running' : ''}`}>{run.status === 'completed' && warnings ? 'Completed with warnings'
            : run.status === 'stopped' ? 'Stopped by owner' : run.status}</span> : <strong>Playback</strong>}
      </div>
      <p>{run.model && `${run.model} · `}{run.source || (processing ? 'Waiting for market data' : 'No source reported')}</p>
      <p>{latest ? run.minutes : prefix.bars.length} min processed{clock && ` · ${simulation ? 'Simulated time' : 'Latest observation'} ${clock}`}</p>
      {view.scanCount != null && <div className="scalp-facts" aria-label="Signal checks">
        {latest && <span>{view.scanCount} scans</span>}
        <span>{setups} technical {setups === 1 ? 'setup' : 'setups'}</span>
        <span>{reviews} model {reviews === 1 ? 'review' : 'reviews'}</span>
        {ineligible > 0 && <span>{ineligible} not sent for review</span>}
        <span>{approvals} approved</span>
        <span>{rejections} rejected</span>
        {failed > 0 && <strong>{failed} failed {failed === 1 ? 'review' : 'reviews'}</strong>}
        {expired > 0 && <strong>{expired} expired</strong>}
        {blocked > 0 && <strong>{blocked} blocked</strong>}
      </div>}
      {failed > 0 && <p>Failed reviews are not rejections. Unconfirmed requests can reserve budget without confirmed billing.</p>}
      {view.reconstructed && <p>Technical setups recomputed from saved candles. Decisions, trades and the original summary are unchanged.</p>}
      {reviewing && <p role="status">Checking {lastEvent.side} setup with {run.model}…</p>}
      {latest && processing && simulation && <progress aria-label="Simulation processing" />}
      {latest && run.error && <div className="error-box" role="alert">{run.error}</div>}
      {latest && !run.error && run.status === 'completed' && run.entries === 0 && prefix.bars.length > 0 &&
        <p>Session completed with no trades. {view.scanCount == null
          ? 'This earlier run did not record scan counts.'
          : !view.scanCount ? 'No entry scans ran.' : !setups ? 'No qualifying setup was found, so no review was needed.'
            : 'See the setup and review timeline below.'}</p>}
      {latest && !prefix.bars.length && !processing && run.status !== 'stopped' && <p>No market candles available. This is not a confirmed no-trade session.</p>}
      {canPlay && <div className="scalp-player" role="group" aria-label="Read-only playback">
        <button className="btn btn-outline btn-sm" type="button" aria-label="Previous observation" disabled={index <= 0} onClick={() => seek(index - 1)}>
          <StepBack size={16} />
        </button>
        <button className="btn btn-outline btn-sm" type="button" onClick={() => {
          if (latest) setCursor(0);
          setPlaying(!playing);
        }}>{playing ? <><Pause size={16} />Pause</> : <><Play size={16} />Play</>}</button>
        <button className="btn btn-outline btn-sm" type="button" aria-label="Next observation" disabled={latest} onClick={() => seek(index + 1)}>
          <StepForward size={16} />
        </button>
        <select aria-label="Observations per second" value={speed} onChange={e => setSpeed(Number(e.target.value))} className="form-input">
          {[1, 4, 8, 16, 32].map(n => <option key={n} value={n}>{n}/sec</option>)}
        </select>
        <input type="range" min={0} max={last} value={index} aria-label="Playback position"
          aria-valuetext={`${clock} · observation ${index + 1} of ${frames.length}`} onChange={e => seek(Number(e.target.value))} />
        <button className="btn btn-ghost btn-sm" type="button" onClick={() => seek(last)} disabled={latest}>Latest</button>
      </div>}
      <RunStats market={market} view={view} prefix={prefix} latest={latest} simulation={simulation} />
      {!!prefix.bars.length && <ScalpChart market={market} bars={prefix.bars} events={prefix.events} />}
      {latest && run.model && <p className={run.failed > 0 ? 'scalp-warning' : undefined}>
        Telegram · {run.sendTelegram || run.sent + run.pending + run.failed > 0
          ? `${run.sent} sent · ${run.pending} pending · ${run.failed} failed or uncertain`
          : simulation ? 'Preview only · no messages sent' : 'Not subscribed'}
      </p>}
      {latest && !!view.deliveries?.length && <details>
        <summary>Delivery by topic</summary>
        {view.deliveries.map((topic, index) => <p key={index}>
          {topic.topic} · thread {topic.thread}: {topic.sent} sent · {topic.pending} pending · {topic.failed} failed, canceled or uncertain
        </p>)}
      </details>}
    </div>
    <Timeline market={market} simulation={simulation} events={prefix.events} />
  </section>;
}

function SavedRun({ market, id, summary, simulation, refreshVersion }: {
  market: Market; id: string; summary: ScalpRunSummary; simulation: boolean; refreshVersion: number;
}) {
  const { id: runId, pending, status } = summary;
  const read = useCallback((signal: AbortSignal) => fetchScalpRun(id, runId, simulation, signal), [id, runId, simulation]);
  const detail = useScalpRead(read, isProcessing(status) || pending ? 3000 : 0, refreshVersion);
  return <>
    {detail.error && <div className="error-box" role="alert">{detail.error}{' '}
      <button type="button" className="btn btn-outline btn-sm" onClick={detail.refresh}>Retry read</button></div>}
    {!detail.data && !detail.error && <p role="status">Loading run…</p>}
    {detail.data && <ScalpRun view={detail.data} market={market} simulation={simulation} />}
  </>;
}

export function RunHistory({ id, market, rows, simulation = false, refreshVersion }: {
  id: string; market: Market; rows: ScalpRunSummary[]; simulation?: boolean; refreshVersion: number;
}) {
  const [selected, setSelected] = useState<string>();
  const current = rows.find(item => item.id === selected) ?? rows[0];
  if (!current) return <p className="portfolio-muted">No {simulation ? 'simulations' : 'daily sessions'} recorded yet.</p>;
  return <>
    <div className="scalp-row">
      <h3>{simulation ? 'Latest 10 simulations' : 'Daily history'}</h3>
      {simulation && <small>Newest first · playback never reruns a session</small>}
    </div>
    <div className="scalp-history" role="group" aria-label="Select a run">
      {rows.map(row => <button type="button" key={row.id} aria-pressed={row.id === current.id} onClick={() => setSelected(row.id)}>
        <strong>{row.date}{simulation && ` · ${row.id.slice(0, 8)}`}</strong>
        <span>{simulation ? `Created ${displayTime(row.createdAt)}` : `${row.status} · ${points(row.points)}`}</span>
        <span>{row.model}</span>
      </button>)}
    </div>
    <SavedRun key={current.id} id={id} market={market} summary={current} simulation={simulation} refreshVersion={refreshVersion} />
  </>;
}
