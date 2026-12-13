import { useCallback } from 'react';
import type { FormEvent } from 'react';
import { fetchSwingSchedule, saveSwingSchedule } from '../portfolioOperationsApi';
import type { SwingSchedule, SwingScheduleUpdate } from '../portfolioOperationsApi';
import type { PortfolioId } from '../portfoliosApi';
import { displayMarket, displayTime } from '../portfolioDisplay';
import { OperationsHeader, OperationsStatus } from './PortfolioOperationsStatus';
import { useOwnerOperations } from './portfolioOperationsState';

function slotLabel(slot: string) {
  switch (slot) {
    case 'watchlist': return 'Nightly watchlist';
    case 'morning': return 'Morning schedule checkpoint';
    case 'afternoon': return 'Afternoon schedule checkpoint';
    default: return slot.replaceAll('_', ' ');
  }
}

function scheduleLabel(value: string) {
  return value.replaceAll('_', ' ').replace(/^./, char => char.toUpperCase());
}

function scheduleIssue(code: string) {
  switch (code) {
    case 'market_data_unavailable': return 'Check access to fresh market data for this portfolio.';
    case 'binding_mismatch': return 'Check the local Claw portfolio binding and grants.';
    case 'missing_dedicated_planner_grant': return 'A dedicated Claw planner grant is missing.';
    case 'missing_dedicated_executor_grant': return 'Scheduled paper fills require an executor grant. Claw chat planning access does not grant execution.';
    case 'auth_unavailable': return 'Check the local runner’s credentials and grants.';
    case 'budget_blocked': return 'Check the planning model budget.';
    case 'worker_interrupted_or_unconfirmed': return 'The runner did not confirm completion. Check the portfolio activity and local runner.';
    case 'window_elapsed': return 'The verified run window elapsed. No catch-up run was started.';
    case 'no_worker_claim': return 'The host did not claim this window. Check that the local runner is online.';
    default: return scheduleLabel(code);
  }
}

function ScheduleConfig({ schedule, disabled, save }: {
  schedule: SwingSchedule; disabled: boolean; save: (data: SwingScheduleUpdate) => void;
}) {
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (disabled) return;
    const form = new FormData(event.currentTarget);
    const enabled = form.has('enabled');
    const postCloseDelayMinutes = schedule.watchlistClockIst ? schedule.postCloseDelayMinutes : Number(form.get('postCloseDelayMinutes'));
    if (!Number.isInteger(postCloseDelayMinutes)) return;
    if (enabled && !schedule.enabled && !confirm(
      'Enable unattended watchlist publication and paper Swing runs? MarketEdge will not ask for approval before each scheduled run.',
    )) return;
    save({ enabled, postCloseDelayMinutes, version: schedule.version });
  }

  return <form className="portfolio-ops-section" onSubmit={submit}>
    <h3>Schedule settings</h3>
    <fieldset className="portfolio-fields" disabled={disabled}>
      <label className="portfolio-checkbox portfolio-field-wide">
        <input type="checkbox" name="enabled" defaultChecked={schedule.enabled} /> Enable unattended paper runs
      </label>
      {schedule.watchlistClockIst ? <p className="portfolio-ops-help">
        Watchlist: <strong>{schedule.watchlistClockIst} IST</strong>{schedule.watchlistClockIst === '05:00' ? ' the morning after each US trading session.' : ' on each India trading day.'}
        {' '}Paper evaluations: every completed five-minute candle during the verified session, including the final candle at close.
      </p> : <label className="portfolio-field">
        <span className="form-label">Planning delay after exchange close (minutes)</span>
        <input className="form-input" type="number" name="postCloseDelayMinutes" step={1} min={1} max={240}
          defaultValue={schedule.postCloseDelayMinutes} required />
      </label>}
    </fieldset>
    <button className="btn btn-primary" type="submit" disabled={disabled}>Save schedule</button>
  </form>;
}

export function PortfolioScheduleSettings({ id, market, disabled }: { id: PortfolioId; market: string; disabled: boolean }) {
  const load = useCallback((signal: AbortSignal) => fetchSwingSchedule(id, signal), [id]);
  const query = useOwnerOperations(load);
  const schedule = query.data;
  const last = schedule?.last;
  const recent = schedule?.recent;
  const runs = recent ?? (last?.status === 'missed' || !last ? [] : [last]);
  return <section className="card portfolio-panel portfolio-operations" aria-label="Unattended Swing schedule">
    <OperationsHeader title="Unattended Swing schedule" refreshing={query.loading} busy={query.pending} onRefresh={query.refresh}>
      {displayMarket(market)} exchange calendar · Independent of Telegram
    </OperationsHeader>
    <OperationsStatus {...query} />
    {schedule && <>
      <p className="portfolio-ops-help">
        For the configured Azure Swing portfolios, Claw uses its MarketEdge API identity. No separate owner grant is needed.
        {schedule.watchlistClockIst
          ? ' Both markets run inside the Claw gateway; no separate Azure workers are needed.'
          : ' An enabled schedule needs running planner and executor workers.'}
        {' '}Paper evaluations need fresh market data.
        You do not need to enable this schedule to ask for a watchlist in chat.
        Missed execution windows do not trigger catch-up trades. All runs are paper-only.
      </p>
      <dl className="portfolio-ops-facts">
        <div><dt>Schedule</dt><dd>{schedule.enabled ? 'Enabled' : 'Disabled'}</dd></div>
        <div><dt>Current status</dt><dd>{scheduleLabel(schedule.status)}</dd></div>
        <div><dt>Next verified window</dt><dd>{!schedule.enabled ? 'Schedule is disabled' : schedule.next
          ? `${slotLabel(schedule.next.slot)} · ${displayTime(schedule.next.dueAt)} to ${displayTime(schedule.next.expiresAt)}`
          : 'No verified window available'}
          {schedule.enabled && schedule.blockers?.length > 0 && <span className="portfolio-muted"> · Blocked until prerequisites are met</span>}
        </dd></div>
      </dl>
      {schedule.blockers?.length > 0 && <ul className="portfolio-ops-blockers">
        {schedule.blockers.map(blocker => <li key={blocker}>{scheduleIssue(blocker)}</li>)}
      </ul>}
      {last?.status === 'missed' && <p className="portfolio-ops-help">
        <strong>Latest opportunity missed:</strong> {slotLabel(last.slot)} · {last.session} · {displayTime(last.dueAt)}.
        {last.errorCode && ` ${scheduleIssue(last.errorCode)}`}
      </p>}
      <ScheduleConfig key={schedule.version} schedule={schedule} disabled={disabled || query.loading || query.pending}
        save={data => { void query.write(() => saveSwingSchedule(id, data), 'Schedule settings saved.'); }} />
      <div className="portfolio-ops-section">
        <h3>{recent ? 'Recent scheduled runs' : 'Latest scheduled run'}</h3>
        {recent && <p className="portfolio-muted">Up to 20 runs claimed by the runner. Unclaimed windows are not run attempts.</p>}
        {runs.length ? <div className="table-scroll" tabIndex={0} role="region" aria-label="Scheduled runs">
          <table className="table" aria-label="Scheduled runs">
            <thead><tr><th scope="col">Session</th><th scope="col">Run</th><th scope="col">Status</th>
              <th scope="col">Last update</th><th scope="col">Issue</th></tr></thead>
            <tbody>{runs.map(run => <tr key={`${run.session}:${run.slot}`}>
              <th scope="row">{run.session}</th><td>{slotLabel(run.slot)}</td><td>{scheduleLabel(run.status)}</td>
              <td>{displayTime(run.finishedAt ?? run.startedAt ?? run.dueAt)}</td>
              <td>{run.errorCode ? scheduleIssue(run.errorCode) : '—'}</td>
            </tr>)}</tbody>
          </table>
        </div> : <p className="portfolio-muted">No scheduled runs recorded.</p>}
      </div>
    </>}
  </section>;
}
