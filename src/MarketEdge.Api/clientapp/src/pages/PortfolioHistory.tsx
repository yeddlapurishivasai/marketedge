import { Fragment, useState, type ReactNode } from 'react';
import { ChevronDown } from 'lucide-react';
import type {
  PortfolioCommand, PortfolioDetail, PortfolioPosition, PortfolioSummary, PortfolioWatchItem, SwingEntryThesis,
} from '../portfoliosApi';
import { displayNumber, displayTime, isActiveWatchItem, isOpenPosition, isPendingCommand, moneyFormatter, pnlTone, positionReturn, riskShareOfEquity, stopDistance } from '../portfolioDisplay';
import { PortfolioDailyLedger } from './PortfolioDailyLedger';

const riskHelp = 'Swing positions only: estimated loss from entry if filled at the stop, including entry and estimated exit fees. Gaps can produce a larger loss. Non-Swing collateral is not a stop or a loss limit.';

const reviewLabels = {
  unreviewed: 'Not yet reviewed',
  keep: 'Retained after review',
  wait_for_retest: 'Above buy zone - wait for retest',
  suspend: 'Entry suspended',
  retire: 'Retired',
  review_unavailable: 'Review unavailable - entry blocked',
} satisfies Record<NonNullable<PortfolioWatchItem['reviewState']>, string>;

const watchlistGroups = [
  { id: 'candidates', title: 'Entry candidates', note: 'Retained and unreviewed setups still require a fresh eligible candle and all entry checks. A review does not confirm current prices or mean buy now.' },
  { id: 'retest', title: 'Waiting for retest', note: 'Not executable now. Only conditionally eligible if a future fresh candle returns to the original trigger–max entry band and passes all entry checks.' },
  { id: 'blocked', title: 'Entry blocked', note: 'Suspended setups and unavailable reviews remain active in the watchlist lifecycle, but execution is blocked.' },
  { id: 'history', title: 'Watchlist history', note: 'Inactive and retired setups are retained for audit. Retired setups use the omitted lifecycle status and cannot open entries.' },
] as const;

function watchlistGroup(item: PortfolioWatchItem): typeof watchlistGroups[number]['id'] {
  if (!isActiveWatchItem(item.status) || item.reviewState === 'retire') return 'history';
  if (item.reviewState === 'suspend' || item.reviewState === 'review_unavailable') return 'blocked';
  if (item.reviewState === 'wait_for_retest') return 'retest';
  return 'candidates';
}

function ProfitValue({ value, currency }: { value: number | null; currency: string }) {
  const tone = pnlTone(value);
  return <span className={`portfolio-pnl is-${tone}`}>
    {tone === 'gain' && '+'}{value == null ? '—' : moneyFormatter(currency)(value)}
  </span>;
}

function EntryThesis({ thesis, original = false }: { thesis?: SwingEntryThesis | null; original?: boolean }) {
  if (!thesis) return <p className="portfolio-muted">No structured entry thesis was recorded for this setup.</p>;
  return <dl className="portfolio-row-facts">
    <div><dt>{original ? 'Original entry thesis' : 'Entry thesis'}</dt><dd>{thesis.setup}</dd></div>
    <div><dt>Confirmation</dt><dd>{thesis.confirmation}</dd></div>
    <div><dt>Invalidation</dt><dd>{thesis.invalidation}</dd></div>
    <div><dt>Why this gets capital</dt><dd>{thesis.priorityRationale}</dd></div>
  </dl>;
}

export function PortfolioMetrics({ portfolio, capital }: { portfolio: PortfolioSummary; capital?: ReactNode }) {
  const money = moneyFormatter(portfolio.currency);
  const totalPnl = portfolio.equity == null ? null : Number((portfolio.equity - portfolio.contributedCapital).toFixed(6));
  const riskShare = riskShareOfEquity(portfolio.totalOpenRiskAmount, portfolio.equity);
  return <dl className="portfolio-metrics" aria-label="Portfolio balances and performance">
    {capital}
    <div className="portfolio-metric-equity"><dt>Portfolio equity</dt><dd>{portfolio.equity == null ? 'Unavailable' : money(portfolio.equity)}</dd>
      <dd className="portfolio-metric-note">{portfolio.equity == null ? 'Position marks unavailable' : 'Cash + marked holdings'}</dd></div>
    <div><dt>Total P&L</dt>
      <dd><ProfitValue value={totalPnl} currency={portfolio.currency} /></dd>
      <dd className="portfolio-metric-note">Realized <ProfitValue value={portfolio.realizedPnl} currency={portfolio.currency} /></dd>
    </div>
    <div><dt>Available cash</dt><dd>{money(portfolio.cash)}</dd><dd className="portfolio-metric-note">Unallocated cash</dd></div>
    <div className="portfolio-risk-metric" title={riskHelp}><dt>{portfolio.agentReservedCapital > 0 ? 'Swing risk at stop' : 'Total open risk'}</dt><dd>{money(portfolio.totalOpenRiskAmount)}</dd>
      <dd className="portfolio-metric-note">{riskShare != null ? `${riskShare} of equity` : 'At current stops'} · incl. fees</dd>
      {portfolio.agentReservedCapital > 0 && <dd className="portfolio-metric-note">Non-Swing collateral: {money(portfolio.agentReservedCapital)}</dd>}
      {portfolio.hasUnboundedOpenRisk && <dd className="portfolio-metric-note">Open short losses can exceed collateral.</dd>}</div>
  </dl>;
}

function HistoryTable({ id, title, empty, columns, children, implicitTitle, note }: {
  id: string;
  title: string;
  empty: string;
  columns: string[];
  children: ReactNode[];
  implicitTitle?: boolean;
  note?: string;
}) {
  return <section className="card portfolio-panel" aria-labelledby={`${id}-title`} id={id}>
    <div className="portfolio-group-header">
      <h2 id={`${id}-title`} className={implicitTitle ? 'portfolio-visually-hidden' : undefined}>{title}</h2>
      {note && <details><summary>How it works</summary><p>{note}</p></details>}
    </div>
    {children.length ? <div className="table-scroll portfolio-table-scroll" tabIndex={0} role="region" aria-labelledby={`${id}-title`}>
      <table className="table" aria-labelledby={`${id}-title`}>
        <thead><tr>{columns.map(column => <th scope="col" key={column}>{column}</th>)}</tr></thead>
        <tbody>{children}</tbody>
      </table>
    </div> : <p className="portfolio-muted portfolio-empty-table">{empty}</p>}
  </section>;
}

interface HistoryProps {
  view: 'positions' | 'watchlist' | 'activity';
  detail: PortfolioDetail;
  disabled: boolean;
  onRemoveWatchItem: (item: PortfolioWatchItem) => void;
  onClosePosition: (position: PortfolioPosition) => void;
  onVoidPosition: (position: PortfolioPosition) => void;
  onCancelCommand: (command: PortfolioCommand) => void;
  readOnly?: boolean;
}

export function PortfolioHistory({
  view, detail, disabled, onRemoveWatchItem, onClosePosition, onVoidPosition, onCancelCommand, readOnly,
}: HistoryProps) {
  const editable = !readOnly && !detail.portfolio.archived;
  const money = moneyFormatter(detail.portfolio.currency);
  const columns = (headings: string[]) => editable ? [...headings, 'Actions'] : headings;
  const pendingPositions = new Set(detail.commands.filter(command => isPendingCommand(command.status)).map(command => String(command.positionId)));
  const tickers = new Map(detail.positions.map(position => [String(position.id), position.ticker]));
  const [expanded, setExpanded] = useState<string | null>(null);

  function disclosure(key: string, ticker: string) {
    const show = expanded === key;
    return <button type="button" className="portfolio-disclosure" aria-expanded={show} aria-controls={key}
      aria-label={`${show ? 'Hide' : 'Show'} ${ticker} details`} onClick={() => setExpanded(show ? null : key)}>
      <ChevronDown size={16} aria-hidden="true" />
    </button>;
  }

  function positionRow(position: PortfolioPosition) {
        const pending = pendingPositions.has(String(position.id));
        const open = isOpenPosition(position.status);
        const agent = position.origin === 'agent';
        const units = position.quantity * (agent ? position.contractMultiplier : 1);
        const swingPnl = position.lastPrice == null ? null : Number(((position.lastPrice - position.entry) * position.quantity).toFixed(6));
        const pnl = open ? (agent ? position.unrealizedPnl : swingPnl) : position.realizedPnl;
        const returnText = positionReturn(pnl, position.entry, units);
        const derivative = agent && position.instrumentType !== 'stock';
        const size = derivative
          ? `${displayNumber(position.quantity)} ${position.instrumentType} ${position.quantity === 1 ? 'contract' : 'contracts'} × ${displayNumber(position.contractMultiplier)}`
          : `${displayNumber(position.quantity)} ${position.quantity === 1 ? 'share' : 'shares'}`;
        const key = `position-detail-${position.id}`;
        return <Fragment key={key}><tr>
          <th scope="row">{position.ticker}<small>{agent && `${position.direction} · `}{size} · {pending ? 'Close pending' : position.status}</small></th>
          <td data-label="Entry">{money(position.entry)}</td><td data-label="Last price">{money(position.lastPrice)}</td>
          {agent ? <td data-label="Risk">No Swing stop<small>Entry collateral {money(position.entryCost)}</small></td> : <td data-label="Stop / risk">{open ? money(position.currentStop) : '—'}
            {open && <small className="portfolio-stop-distance">{stopDistance(position.currentStop, position.lastPrice)}</small>}
            <small title={riskHelp}>{open ? 'Risk' : 'Initial risk'} {money(open ? position.openRiskAmount : position.initialRiskAmount)}</small></td>}
          <td data-label="P&L"><ProfitValue value={pnl} currency={detail.portfolio.currency} />
            <small className={`portfolio-return portfolio-pnl is-${pnlTone(pnl)}`}
              title={open ? 'Unrealized return on entry value, before fees' : 'Realized return on entry value'}>{returnText}</small></td>
          <td>{disclosure(key, position.ticker)}</td>
        </tr><tr id={key} hidden={expanded !== key} className="portfolio-expanded-row"><td colSpan={6}>
          <dl className="portfolio-row-facts">
            <div><dt>Entry</dt><dd>{money(position.entry)}</dd></div>
            {agent ? <>
              <div><dt>Origin</dt><dd>Legacy simulation</dd></div>
              <div><dt>Instrument / side</dt><dd>{position.instrumentType} / {position.direction}</dd></div>
              <div><dt>Entry collateral</dt><dd>{money(position.entryCost)}{position.direction === 'short' && ' · not a loss limit'}</dd></div>
            </> : <>
              <div><dt>Initial stop</dt><dd>{money(position.initialStop)}</dd></div>
              <div><dt>{open ? 'Current stop' : 'Last recorded stop'}</dt><dd>{money(position.currentStop)}</dd></div>
              <div title={riskHelp}><dt>Initial trade risk</dt><dd>{money(position.initialRiskAmount)}</dd></div>
              <div title={riskHelp}><dt>Open risk at stop</dt><dd>{money(position.openRiskAmount)}</dd></div>
            </>}
            <div><dt>Last mark</dt><dd>{[position.source, position.markAt && displayTime(position.markAt)].filter(Boolean).join(' · ') || 'Unavailable'}</dd></div>
            <div><dt>{open ? 'Unrealized P&L · before fees' : 'Realized P&L'}</dt><dd><ProfitValue value={pnl} currency={detail.portfolio.currency} /></dd></div>
            <div><dt>Return on entry value</dt><dd>{returnText}</dd></div>
          </dl>
          {!agent && <EntryThesis thesis={detail.positionTheses?.[String(position.id)]?.entryThesis} />}
          {editable && open && <div className="portfolio-row-actions">
              <button type="button" className="btn btn-outline btn-sm" aria-label={`${agent ? 'Record simulated close' : 'Request close'} for ${position.ticker}`}
                disabled={disabled || pending} onClick={() => onClosePosition(position)}>{agent ? 'Record simulated close' : 'Request close'}</button>
              <button type="button" className="btn btn-outline btn-sm" aria-label={`Void ${position.ticker} position`}
                disabled={disabled} onClick={() => onVoidPosition(position)}>Void</button>
          </div>}
        </td></tr></Fragment>;
  }

  const open = detail.positions.filter(position => isOpenPosition(position.status));
  const closed = detail.positions.filter(position => !isOpenPosition(position.status));
  const positionColumns = ['Instrument', 'Entry', 'Last price', 'Stop / risk', 'P&L', 'Details'];

  return <>
    {view === 'positions' && <>
    <div className="position-heading">Open positions <span>{open.length}</span></div>
    <HistoryTable id="portfolio-positions" title="Positions" empty="No open positions." implicitTitle
      columns={positionColumns}>
      {open.map(positionRow)}
    </HistoryTable>
    {!!detail.commands.length && <HistoryTable id="portfolio-commands" title="Close requests" empty="No close requests yet."
      columns={columns(['Position', 'Status', 'Requested at'])}>
      {detail.commands.map(command => <tr key={command.id}>
        <th scope="row">{tickers.get(String(command.positionId)) ?? command.positionId}</th>
        <td data-label="Status">{command.status}</td><td data-label="Requested at">{displayTime(command.at)}</td>
        {editable && <td>{isPendingCommand(command.status)
          ? <button type="button" className="btn btn-outline btn-sm" aria-label={`Cancel close command ${command.id}`}
              disabled={disabled} onClick={() => onCancelCommand(command)}>Cancel request</button>
          : '—'}</td>}
      </tr>)}
    </HistoryTable>}
    {!!closed.length && <details className="portfolio-past">
      <summary>Closed and voided positions ({closed.length})</summary>
      <HistoryTable id="portfolio-closed" title="Position history" empty="No past positions." implicitTitle
        columns={positionColumns}>{closed.map(positionRow)}</HistoryTable>
    </details>}
    </>}
    {view === 'watchlist' && <div id="portfolio-watchlist">
    {watchlistGroups.map(group => {
      const items = detail.watchlist.filter(item => watchlistGroup(item) === group.id);
      if (!items.length && (detail.watchlist.length || group.id !== 'candidates')) return null;
      const history = group.id === 'history';
      const table = <HistoryTable id={`portfolio-watchlist-${group.id}`} title={`${group.title} (${items.length})`}
        empty="No watchlist setups yet." note={items.length ? group.note : undefined} implicitTitle={history}
        columns={['Instrument', 'Confidence', 'Trigger', 'Max entry', 'Stop', 'Details']}>
      {items.map(item => {
        const key = `watch-detail-${item.id}`;
        const reviewState = item.reviewState ?? 'unreviewed';
        return <Fragment key={key}><tr>
          <th scope="row" className="portfolio-watch-instrument">{item.ticker}
            <span className="portfolio-status portfolio-review-badge">{reviewLabels[reviewState]}</span>
            <small>Priority {displayNumber(item.reviewPriority ?? item.rank)} · original rank {displayNumber(item.rank)} · {item.status}</small>
          </th><td data-label="Confidence">{displayNumber(item.confidence)} / 100
            <meter aria-label={`${item.ticker} confidence`} value={item.confidence} min={0} max={100} />
          </td>
          <td data-label="Trigger">{money(item.trigger)}</td><td data-label="Max entry">{money(item.maxEntry)}</td><td data-label="Stop">{money(item.stop)}</td>
          <td>{disclosure(key, item.ticker)}</td>
        </tr><tr id={key} hidden={expanded !== key} className="portfolio-expanded-row"><td colSpan={6}>
          <p className="portfolio-review-reason"><strong>Review reason:</strong> {item.reviewReason || 'No review reason recorded.'}</p>
          {(item.reviewedForSession || item.reviewedAt) && <small>
            {item.reviewedForSession && <>Review session {item.reviewedForSession}</>}
            {item.reviewedForSession && item.reviewedAt && ' · '}
            {item.reviewedAt && <>Reviewed {displayTime(item.reviewedAt)}</>}
          </small>}
          <dl className="portfolio-row-facts">
            <div><dt>Effective priority</dt><dd>{displayNumber(item.reviewPriority ?? item.rank)}</dd></div>
            <div><dt>Original accepted rank</dt><dd>{displayNumber(item.rank)}</dd></div>
            <div><dt>Review session</dt><dd>{item.reviewedForSession || '—'}</dd></div>
            <div><dt>Reviewed at</dt><dd>{displayTime(item.reviewedAt)}</dd></div>
            <div><dt>Confidence</dt><dd>{displayNumber(item.confidence)} / 100</dd></div>
            <div><dt>Original trigger</dt><dd>{money(item.trigger)}</dd></div>
            <div><dt>Original max entry</dt><dd>{money(item.maxEntry)}</dd></div>
            <div><dt>Original stop</dt><dd>{money(item.stop)}</dd></div><div><dt>Max shares</dt><dd>{displayNumber(item.maxQuantity)}</dd></div>
            <div><dt>Target session</dt><dd>{item.targetSession ?? 'Next trading day'}</dd></div><div><dt>First session</dt><dd>{item.firstSession ?? 'Next trading day'}</dd></div>
            <div><dt>Expires</dt><dd>{item.lastSession ?? `After 10 trading sessions from ${item.firstSession ?? 'the next trading day'}`}</dd></div>
          </dl>
          <p className="portfolio-setup-notes"><strong>Original rationale:</strong> {item.reason}</p>
          <EntryThesis thesis={item.entryThesis} original />
          {item.replacement && <p className="portfolio-setup-notes"><strong>Conditional replacement for {tickers.get(item.replacement.positionId) ?? item.replacement.positionId}:</strong>{' '}
            {item.replacement.reason} This is not a close order.</p>}
          {editable && isActiveWatchItem(item.status) && <button type="button" className="btn btn-outline btn-sm" aria-label={`Remove ${item.ticker} from watchlist`}
            disabled={disabled} onClick={() => onRemoveWatchItem(item)}>Remove</button>}
        </td></tr></Fragment>;
      })}
      </HistoryTable>;
      return history ? <details key={group.id} className="portfolio-past">
        <summary>{group.title} ({items.length})</summary>{table}
      </details> : <Fragment key={group.id}>{table}</Fragment>;
    })}
    </div>}
    {view === 'activity' && <PortfolioDailyLedger key={`${detail.portfolio.id}:${detail.portfolio.revision}`}
      portfolio={detail.portfolio} />}
  </>;
}
