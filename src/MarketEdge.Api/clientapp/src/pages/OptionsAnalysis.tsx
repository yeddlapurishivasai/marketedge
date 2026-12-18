import { useEffect, useRef, useState } from 'react';
import { History, LoaderCircle, X } from 'lucide-react';
import { fetchAnalysisHistory } from '../optionsApi';
import type {
  AnalysisReceipt, IndexCode, PredictionOutput, PriceBand, RangeOutlook, ReferenceAnalytics,
  SellingReference, SlotId, SpreadSide, StopSide, TargetStops,
} from '../optionsApi';
import type { IndexWorkspace } from './useOptionsWorkspace';
import OptionsGreeks from './OptionsGreeks';
import { day, format, instant, money, percent } from './optionsFormat';

const slots: { id: SlotId; name: string; weight: number }[] = [
  { id: 'W1', name: 'Nearest weekly', weight: 5 },
  { id: 'W2', name: 'Next weekly', weight: 10 },
  { id: 'M1', name: 'Nearest monthly', weight: 20 },
  { id: 'M2', name: 'Following monthly', weight: 35 },
  { id: 'M3', name: 'Second following monthly', weight: 50 },
];

const band = (value?: PriceBand) => value?.low != null && value.high != null
  ? `${format(value.low)} – ${format(value.high)}` : 'Unavailable';

function useSnapshotAge(asOf: string, dated: boolean) {
  const [now, setNow] = useState(() => Date.now());
  const until = Date.parse(asOf) + 60_000;
  const aged = !Number.isFinite(until) || now >= until;
  useEffect(() => {
    if (dated || aged) return;
    const timer = setTimeout(() => setNow(Date.now()), Math.max(0, until - Date.now()));
    return () => clearTimeout(timer);
  }, [dated, aged, until]);
  return { aged, until };
}

function LegacyStopRow({ output, role, columns, historical }: {
  output: PredictionOutput; role: RangeOutlook['role']; columns: number; historical: boolean;
}) {
  const plan = output.manualExits;
  const carry = role === 'expiry';
  const rule = (plan ?? output.reference)?.[carry ? 'carry' : 'intraday'];
  const deadline = carry ? plan?.carryExitBy : plan?.intradayExitBy;
  const planning = plan?.planningOnly ?? output.reference?.planningOnly ?? false;
  const { aged } = useSnapshotAge(output.asOf, historical || planning || !rule);
  const by = deadline ?? rule?.exitBy;
  if (!by) return null;
  const label = !carry ? 'Intraday SL' : output.slot.startsWith('W') ? 'Weekly SL' : 'Carry SL';
  const status = historical ? 'Historical' : planning ? 'Planning only' : aged ? 'Stale' : null;
  return <tfoot><tr>
    <th scope="row">{label}<small>{rule?.candleMinutes ?? (carry ? 15 : 5)}m close</small></th>
    <td colSpan={columns}>
      {rule ? <div className="options-stop-levels">
        <span>PE ≤ {format(rule.lower)}</span><span>CE ≥ {format(rule.upper)}</span>
      </div> : <span>Unavailable</span>}
      <small>{rule && `${rule.symbol} · `}By <time dateTime={by}>{new Date(by).toLocaleTimeString('en-GB',
        { timeZone: 'Asia/Kolkata', hour: '2-digit', minute: '2-digit' })} IST</time>{status && ` · ${status}`}</small>
    </td>
  </tr></tfoot>;
}

const stopLabels: Record<StopSide['status'], string> = {
  confirmed: 'Confirmed', provisional: 'Provisional', planning: 'Planning only', breached: 'Breached',
  stale: 'Stale · historical only', expired: 'Time expired', missing: 'Missing data', conflict: 'Conflict',
};

function remainingMs(receipt: AnalysisReceipt | undefined, generatedAt: string, deadline: number) {
  if (!receipt) return 0;
  // Only compare server timestamps. Elapsed wall time also covers devices that suspend the monotonic clock.
  const serverTime = Math.max(Date.parse(generatedAt), receipt.serverDate ?? 0);
  const elapsed = Math.max(0, Date.now() - receipt.wallTime, (globalThis.performance?.now() ?? 0) - receipt.monotonicTime);
  return deadline - serverTime - elapsed;
}

function useStaleSnapshot(receipt: AnalysisReceipt | undefined, generatedAt: string, deadline: number) {
  const [stale, setStale] = useState(() => !(remainingMs(receipt, generatedAt, deadline) > 0));
  useEffect(() => {
    if (stale) return;
    let timer: ReturnType<typeof setTimeout>;
    function check() {
      clearTimeout(timer);
      const remaining = remainingMs(receipt, generatedAt, deadline);
      if (remaining > 0) timer = setTimeout(check, Math.ceil(remaining));
      else setStale(true);
    }
    timer = setTimeout(check, Math.ceil(remainingMs(receipt, generatedAt, deadline)));
    document.addEventListener('visibilitychange', check);
    window.addEventListener('pageshow', check);
    window.addEventListener('focus', check);
    return () => {
      clearTimeout(timer);
      document.removeEventListener('visibilitychange', check);
      window.removeEventListener('pageshow', check);
      window.removeEventListener('focus', check);
    };
  }, [receipt, generatedAt, deadline, stale]);
  return stale;
}

function StopLevel({ side, stop, dated }: { side: SpreadSide['side']; stop: StopSide; dated: boolean }) {
  const label = stop.status === 'provisional' && stop.code === 'opening' ? 'Provisional opening'
    : dated && stop.status === 'confirmed' ? 'Confirmed at capture' : stopLabels[stop.status];
  return <div className="options-stop-side" data-status={stop.status} data-basis={stop.basis}>
    {side} {side === 'PE' ? '≤' : '≥'} {format(stop.level)} · {stop.basis === 'spot' ? 'Spot invalidation only' : 'Futures SL'}
    {' · '}<strong>{label}</strong>
    {stop.reason && stop.reason !== stop.spread?.reason && <small>{stop.reason}</small>}
  </div>;
}

function SpreadRow({ side, stop, columns, paired, dated }: {
  side: SpreadSide['side']; stop: StopSide; columns: number; paired: boolean; dated: boolean;
}) {
  const spread = stop.spread?.side === side ? stop.spread : null;
  const pair = paired && stop.status === 'confirmed' && stop.basis === 'future' ? spread?.pair : null;
  return <tr className="options-spread-row" data-side={side}>
    <th scope="row">{side} spread{pair && <small>INR / lot{dated && ' · Historical only'}</small>}</th>
    <td colSpan={columns}>
      <details>
        {pair ? <>
          <summary><span className="options-spread-summary">
            <span><small>Sell</small>{format(pair.sell)}</span>
            <span><small>Buy hedge</small>{format(pair.buy)}</span>
            <span><small>Net credit</small>{money(pair.netCredit)}</span>
            <span><small>Stressed loss</small>{money(pair.stressedLoss)}</span>
            <span><small>Reward:risk</small>{pair.rewardRisk.toFixed(2)}:1</span>
          </span></summary>
          <small>Sell {pair.shortSymbol} · Buy {pair.hedgeSymbol} · {format(pair.lotSize)} units per lot</small>
          <small>Net gain at time exit {money(pair.reward)} · Estimated costs {money(pair.estimatedCosts)}
            {' · '}Intact expiry max loss {money(pair.maxLoss)} per lot</small>
          <small>Modeled reward / stressed SL loss, not a probability or guaranteed fill. Method: {pair.method}</small>
        </> : <summary>{spread?.reason || stop.reason || 'No qualifying pair recorded.'}</summary>}
        <small>Stop code: {stop.code}</small>
      </details>
    </td>
  </tr>;
}

function TargetRows({ stops, output, columns, receipt, historical }: {
  stops: TargetStops; output: PredictionOutput; columns: number; receipt?: AnalysisReceipt; historical: boolean;
}) {
  const { put, call, validUntil, exitBy } = stops;
  const deadline = Math.min(Date.parse(validUntil ?? ''), Date.parse(exitBy));
  const stale = useStaleSnapshot(historical ? undefined : receipt, output.generatedAt, deadline);
  const timed = validUntil || put.status === 'confirmed' || call.status === 'confirmed';
  const horizon = stops.role !== 'expiry' ? 'Intraday' : output.slot.startsWith('W') ? 'Weekly carry' : 'Monthly carry';
  const future = put.basis === 'future' || call.basis === 'future';
  const paired = columns === 2 && !!stops.symbol && !!stops.futureExpiry && !!output.expiry;
  return <tfoot className="options-target-stops">
    <tr>
      <th scope="row">{horizon}<small>{stops.candleMinutes}m {future ? 'close' : '· No futures SL'}</small></th>
      <td colSpan={columns}>
        <div className="options-side-levels">
          <StopLevel side="PE" stop={put} dated={stale} />
          <StopLevel side="CE" stop={call} dated={stale} />
        </div>
        <small>{future && stops.symbol && <>Future: {stops.symbol} · {day(stops.futureExpiry)} · </>}
          Exit by <time dateTime={exitBy}>{day(exitBy)} {new Date(exitBy).toLocaleTimeString('en-GB',
            { timeZone: 'Asia/Kolkata', hour: '2-digit', minute: '2-digit' })} IST</time>
          {(historical || timed) && <span className="options-snapshot-state" aria-live="polite">
            {' · '}{historical ? 'Historical only' : stale ? 'Stale · historical only' : `Snapshot until ${instant(new Date(deadline).toISOString())}`}
          </span>}
        </small>
      </td>
    </tr>
    <SpreadRow side="PE" stop={put} columns={columns} paired={paired} dated={stale} />
    <SpreadRow side="CE" stop={call} columns={columns} paired={paired} dated={stale} />
  </tfoot>;
}

function Reference({ reference: ref, analytics, historical, asOf }: {
  reference: SellingReference; analytics?: ReferenceAnalytics | null; historical: boolean; asOf: string;
}) {
  const grossOnly = ref.estimatedCosts == null || ref.netCredit == null || ref.netMaxLoss == null;
  const planning = ref.planningOnly || grossOnly;
  const { aged, until } = useSnapshotAge(asOf, historical || planning);
  if (ref.legs?.length !== 4 || !ref.intraday) return <p>Complete hedged reference unavailable.</p>;
  return <details className="options-reference">
    <summary>Hedged reference · {historical ? 'Historical only' : planning ? 'Planning only' : aged ? 'Historical only · over 60s old' : `Snapshot until ${instant(new Date(until).toISOString())}`}
      {' '}· {grossOnly ? 'Gross' : 'Net'} max loss {money(grossOnly ? ref.grossMaxLoss : ref.netMaxLoss)} / lot</summary>
    <p>{historical || (aged && !planning) ? 'Original reference and instructions, not current levels.' : 'Revalidate all prices and conditions live before entry.'}</p>
    <div className="options-legs">
      {ref.legs.map(leg => <div key={leg.symbol}>
        <strong>{leg.action} {leg.type} · {format(leg.strike)}</strong><small>{leg.symbol}</small>
      </div>)}
    </div>
    <h4>Intact expiry payoff · one lot ({format(ref.lotSize)} units)</h4>
    <dl className="options-term">
      <div><dt>Gross credit / max profit</dt><dd>{money(ref.grossCredit)}</dd></div>
      <div><dt>Gross max loss</dt><dd>{money(ref.grossMaxLoss)}</dd></div>
      <div><dt>Gross breakevens</dt><dd>{format(ref.lowerBreakeven)} / {format(ref.upperBreakeven)}</dd></div>
      <div><dt>Estimated costs</dt><dd>{ref.estimatedCosts == null ? 'Unknown' : money(ref.estimatedCosts)}</dd></div>
      {!grossOnly && <>
        <div><dt>Net credit / max profit</dt><dd>{money(ref.netCredit)}</dd></div>
        <div><dt>Net max loss</dt><dd>{money(ref.netMaxLoss)}</dd></div>
      </>}
    </dl>
    {grossOnly && <p>Gross-only illustration. Net risk unavailable.</p>}
    <small>Expiry bounds assume all four legs stay intact. They do not measure margin, slippage or legging risk.</small>
    <p>{ref.instructions}</p>
    <small>No monitoring or stop orders. Gaps can bypass a boundary; fills are not guaranteed.</small>
    {analytics?.legs?.length === ref.legs.length && <details className="options-methodology">
      <summary>Leg Greeks at capture</summary>
      <OptionsGreeks labels={ref.legs.map(leg => leg.symbol)} legs={analytics.legs} net={analytics.netGreeks} />
    </details>}
  </details>;
}

function OutlookTable({ target, baseline, output, historical, receipt }: {
  target: RangeOutlook; baseline?: RangeOutlook; output: PredictionOutput; historical: boolean; receipt?: AnalysisReceipt;
}) {
  const values = baseline ? [target, baseline] : [target];
  const stops = output.stops?.find(item => item.role === target.role);
  return <table className="options-comparison">
    <caption>{target.label} · <time dateTime={target.targetAt}>{day(target.targetAt)}</time></caption>
    <thead><tr><th scope="col">Outlook</th>
      <th scope="col">{baseline ? 'AI forecast' : output.source === 'calculated' ? 'Calculated' : 'AI-selected'}</th>
      {baseline && <th scope="col">Calculated</th>}
    </tr></thead>
    <tbody>
      <tr><th scope="row">Travel range</th>{values.map((v, i) => <td key={i}>{band(v.travel)}</td>)}</tr>
      <tr><th scope="row">Close band</th>{values.map((v, i) => <td key={i}>{band(v.close)}</td>)}</tr>
      <tr><th scope="row">Direction</th>
        {values.map((v, i) => <td key={i} className={`options-direction is-${v.direction}`}>{v.direction || 'Unavailable'}</td>)}
      </tr>
    </tbody>
    {stops && <TargetRows key={output.generatedAt} stops={stops} output={output} columns={values.length}
      receipt={receipt} historical={historical} />}
    {!output.stops && (output.manualExits || output.reference) &&
      <LegacyStopRow key={output.asOf} output={output} role={target.role} columns={values.length} historical={historical} />}
  </table>;
}

function Forecast({ output, analytics, historical = false, receipt }: {
  output: PredictionOutput; analytics?: ReferenceAnalytics | null; historical?: boolean; receipt?: AnalysisReceipt;
}) {
  const calculated = output.source === 'calculated';
  const baseline = !calculated && output.calculatedOutlooks?.length ? output.calculatedOutlooks : null;
  const opening = output.stops && output.limitations?.find(item => item.startsWith('Provisional opening outlook'));
  const merged = output.outlooks?.find(item => item.role === 'day-expiry');
  const targets = merged ? [merged] : ['day', 'expiry'].flatMap(role => {
    const target = output.outlooks?.find(item => item.role === role);
    return target ? [target] : [];
  });
  return <div className="options-forecast">
    <div className="options-forecast-meta">
      <strong className={calculated ? 'options-calculated' : undefined}>
        {calculated ? 'Calculated - non-AI' : baseline ? 'AI vs calculated' : 'AI-selected scenario (legacy)'}
      </strong>
      <span>Generated {instant(output.generatedAt)}</span>
      <span>Data cutoff {instant(output.asOf)}</span>
      <span>Expiry {day(output.expiry)}</span>
      {opening && <strong className="options-calculated">{opening}</strong>}
    </div>
    {targets.map(target => <OutlookTable key={target.role} target={target} output={output} historical={historical} receipt={receipt}
      baseline={baseline?.find(item => item.role === target.role && item.targetAt === target.targetAt)} />)}
    {!targets.length && <p>Dated outlooks unavailable.</p>}
    {output.stops && <small>PE and CE are separate alternatives. Each futures SL applies to both legs of its spread.
      {' '}No monitoring or automatic exits.</small>}
    {!output.stops && output.reference && <Reference key={output.asOf} reference={output.reference} asOf={output.asOf}
      historical={historical} analytics={historical ? null : analytics} />}
    <details className="options-methodology">
      <summary>Evidence &amp; limitations ({output.limitations?.length ?? 0}) · Effective fundamentals {percent(output.effectiveFundamentalPct)}</summary>
      {baseline && <p>Same market snapshot. Foundry did not see the calculated forecast.</p>}
      {output.stops ? <>
        <p>A confirmed SL uses the first completed futures close at or beyond its level, or the time exit, whichever comes first.
          Gaps and slippage can increase losses. Spot boundaries invalidate the forecast only. Revalidate before entry.</p>
        {output.pricingSource && <p>Pricing: {output.pricingSource}{output.pricingAsOf && ` · ${day(output.pricingAsOf)}`}</p>}
      </> : <>
        {output.manualExits && <p>SL uses the first completed futures close at or beyond the short put (PE) or short call (CE) level,
          or the time exit, whichever comes first. Premiums can spike earlier. No monitoring or automatic exits.</p>}
        {output.manualExits?.limitation && <p>{output.manualExits.limitation}</p>}
        {baseline && output.reference && <p>Both short strikes are outside both expiry travel ranges.</p>}
        {(output.referenceLimitation || !output.reference) && <p>Hedged reference: {output.referenceLimitation || 'Unavailable'}</p>}
      </>}
      <p>Expiry directional weight: {percent(output.fundamentalPct)} fundamentals, {percent(output.effectiveFundamentalPct)} effective.
        {' '}Distinct day estimates use short-horizon evidence. Weights are not probabilities.</p>
      <p>{baseline && 'Calculated forecast: '}{(baseline ?? targets).map(item => `${item.label}: ${format(item.samples)} samples to ${instant(item.targetAt)}`).join(' · ')}</p>
      {!!output.reasons?.length && <ul>{output.reasons.map((item, i) => <li key={i}>{item}</li>)}</ul>}
      {!!output.limitations?.length && <ul className="options-data-warnings">{output.limitations.map((item, i) => <li key={i}>{item}</li>)}</ul>}
      <small>Rules {output.rulesVersion}
        {!calculated && <> · {output.model} · Prompt {output.promptVersion} · {format(output.inputTokens)} in / {format(output.outputTokens)} out
          {output.costUsd != null && ` · US$${format(output.costUsd, 6)}`}</>}
      </small>
    </details>
  </div>;
}

function AnalysisHistory({ indexCode, slot }: { indexCode: IndexCode; slot: SlotId }) {
  const dialog = useRef<HTMLDialogElement>(null);
  const button = useRef<HTMLButtonElement>(null);
  const active = useRef<AbortController | null>(null);
  const [items, setItems] = useState<PredictionOutput[] | null>(null);
  const [error, setError] = useState('');
  useEffect(() => () => active.current?.abort(), []);
  async function open() {
    const controller = new AbortController();
    active.current?.abort();
    active.current = controller;
    setItems(null);
    setError('');
    dialog.current?.showModal();
    try {
      const result = await fetchAnalysisHistory(indexCode, slot, controller.signal);
      if (!controller.signal.aborted) setItems((result.items ?? []).filter(item =>
        item.source === 'ai' && item.indexCode === indexCode && item.slot === slot).slice(0, 20));
    } catch (reason) {
      if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : 'History unavailable.');
    }
  }
  const title = `options-history-${slot}`;
  return <>
    <button ref={button} className="btn btn-secondary" type="button" onClick={open} aria-haspopup="dialog">
      <History size={15} aria-hidden="true" /> History
    </button>
    <dialog ref={dialog} className="options-history" aria-labelledby={title} onClose={() => {
      active.current?.abort();
      setItems(null);
      button.current?.focus();
    }}>
      <header>
        <h2 id={title}>{indexCode} · {slot} history</h2>
        <button className="btn btn-ghost" type="button" aria-label="Close history" onClick={() => dialog.current?.close()}>
          <X size={20} aria-hidden="true" />
        </button>
      </header>
      <p className="options-muted">Last 20 successful AI predictions, newest first. Dates and instructions reflect each original run.</p>
      {error ? <p role="alert" className="options-error">{error}</p> : !items ? <p role="status">Loading history…</p>
        : !items.length ? <p>No saved AI predictions yet.</p> : items.map((item, i) =>
          <details key={`${item.generatedAt}:${i}`} open={i === 0}>
            <summary>{instant(item.generatedAt)} · Expiry {day(item.expiry)}</summary>
            <Forecast output={item} historical />
          </details>)}
    </dialog>
  </>;
}

export default function OptionsAnalysis({ indexCode, connected, current, run }: {
  indexCode: IndexCode; connected: boolean; current: IndexWorkspace; run: (slot: SlotId) => void;
}) {
  const market = current.result?.market;
  return <div className="options-analysis">
    <p className="options-muted">Each run fetches fresh Zerodha data for one slot. Travel covers the path to the target; close estimates the final level. Neither is guaranteed.</p>
    {slots.map(({ id, name, weight }) => {
      const slot = market?.slots?.find(item => item.id === id);
      const nominal = slot?.fundamentalPct ?? weight;
      const state = current.runs?.[id];
      const previous = current.previousExpiries?.[id];
      const latest = state?.calculated ?? state?.ai;
      const older = latest && market && Date.parse(latest.output.asOf) < Date.parse(market.cutoff);
      return <article key={`${indexCode}:${id}`} className="options-slot" aria-labelledby={`options-title-${id}`}>
        <div className="options-slot-bar">
          <div>
            <h2 id={`options-title-${id}`}><span>{id}</span> {name}</h2>
            <small>{percent(nominal)} fundamentals · {percent(100 - nominal)} other</small>
          </div>
          <div>
            <strong>{slot?.expiry ? day(slot.expiry) : market ? 'Expiry unavailable' : 'Expiry resolved on fetch'}</strong>
            {slot?.sessions != null && <small>{slot.sessions} {slot.sessions === 1 ? 'session' : 'sessions'} remaining</small>}
          </div>
          <div className="options-slot-actions">
            <button type="button" className="btn btn-primary" onClick={() => run(id)} disabled={!connected || state?.pending}>
              {state?.pending ? <><LoaderCircle size={15} className="options-spin" aria-hidden="true" /> Running…</> : 'Run AI analysis'}
            </button>
            <AnalysisHistory indexCode={indexCode} slot={id} />
          </div>
        </div>
        {slot?.unavailableReason && <p>{slot.unavailableReason}</p>}
        {previous && slot?.expiry && <p>Rolled from {day(previous)} to {day(slot.expiry)}.</p>}
        {slot?.overlap && <p className="options-muted">Shared expiry with {slot.overlap} · not independent confirmation.</p>}
        {state?.pending && <p role="status">Fetching fresh data for {id}…</p>}
        {state?.error && <p role="alert" className="options-error">{state.error}</p>}
        {state?.replayed && <p>Previously completed request · no fresh capture.</p>}
        {older && <p>Market Data is newer than this forecast.</p>}
        {latest && <Forecast {...latest} historical={older || state?.replayed} />}
        {state?.calculated && state.ai && <details className="options-earlier">
          <summary>Earlier successful AI prediction · {instant(state.ai.output.generatedAt)}</summary>
          <Forecast output={state.ai.output} historical />
        </details>}
      </article>;
    })}
  </div>;
}
