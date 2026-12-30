import { useEffect, useState } from 'react';
import { History } from 'lucide-react';
import { fetchNightlyRuns, type AutomationOutcome, type NightlyRun, type NightlyRunPage } from '../portfoliosApi';
import { StopReviewButton } from './PortfolioRuns';

const time = new Intl.DateTimeFormat('en-IN', {
  day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit',
  hourCycle: 'h23', timeZone: 'Asia/Kolkata',
});
const labels = { queued: 'Queued', running: 'In progress', completed: 'Completed', stopped: 'Stopped', failed: 'Failed' };
const active = (job: AutomationOutcome) => job.status === 'queued' || job.status === 'running';

function deliveryText(delivery: NightlyRun['telegram']) {
  if (!delivery) return 'No Telegram message';
  const { total, sent, pending, lastSentAt } = delivery;
  if (sent === total) return lastSentAt ? `Telegram sent · ${time.format(new Date(lastSentAt))} IST` : 'Telegram sent';
  const missing = total - sent - pending;
  return `Telegram: ${sent}/${total} parts sent${pending ? ` · ${pending} pending` : ''}${missing ? ` · ${missing} unconfirmed` : ''}`;
}

export function PortfolioNightlyRuns({ id, name, latest, stage, online, refresh, readOnly }: {
  readOnly?: boolean;
  id: string; name: string; latest?: AutomationOutcome | null; stage?: string | null;
  online?: boolean; refresh: () => void;
}) {
  const [cursors, setCursors] = useState<string[]>([]);
  const [page, setPage] = useState<NightlyRunPage>();
  const [error, setError] = useState('');
  const [reload, setReload] = useState(0);
  const before = cursors.at(-1);

  useEffect(() => {
    const controller = new AbortController();
    let timer: number;
    async function load() {
      try {
        const result = await fetchNightlyRuns(id, before, controller.signal);
        if (controller.signal.aborted) return;
        setPage(result);
        setError('');
        if (result.runs.some(r => active(r.job) || r.telegram?.pending))
          timer = window.setTimeout(load, 5000);
      } catch (e) {
        if (!controller.signal.aborted) setError(e instanceof Error ? e.message : 'Unable to load nightly runs.');
      }
    }
    void load();
    return () => { controller.abort(); window.clearTimeout(timer); };
  }, [id, before, latest?.id, latest?.status, reload]);

  function changePage(next: string[]) {
    setPage(undefined);
    setCursors(next);
  }

  // Pin a freshly accepted job even while viewing older pages, without adding
  // a second row when the history request catches up.
  const runs = [...(page?.runs ?? [])];
  if (latest) {
    const index = runs.findIndex(r => r.job.id === latest.id);
    const saved = runs[index];
    if (!saved || Date.parse(latest.at) >= Date.parse(saved.job.at)) {
      if (active(latest)) {
        if (saved) runs.splice(index, 1);
        runs.unshift({ job: latest, model: saved?.model ?? null, stage: stage ?? saved?.stage ?? null, telegram: null });
      } else if (saved && active(saved.job)) {
        runs[index] = { ...saved, job: latest, stage: null };
      }
    }
  }

  return <section className="nightly-history" aria-label="Nightly run history">
    <header>
      <h3><History size={17} aria-hidden="true" /> Nightly run history</h3>
      <button type="button" className="btn btn-ghost btn-sm" onClick={() => setReload(n => n + 1)}>Refresh runs</button>
    </header>
    {error && <p className="error-box" role="alert">{error}</p>}
    {!error && !runs.length && <p className="portfolio-muted">{page ? 'No nightly runs yet.' : 'Loading nightly runs...'}</p>}
    {!!runs.length && <ol>
      {runs.map(({ job, model, stage: phase, telegram }) => {
        const live = active(job);
        const info = live ? online === false ? 'Worker offline' : phase ?? (job.status === 'queued' ? 'Waiting for worker' : 'Running')
          : job.status === 'completed' ? deliveryText(telegram) : job.detail;
        return <li key={job.id}>
          <span role="status" className={`run-state ${live && online ? 'is-running' : job.status === 'completed' ? 'is-online' : job.status === 'failed' ? 'is-failed' : ''}`}>
            {job.status === 'running' && online === false ? 'Not reporting' : labels[job.status]}
          </span>
          <div>
            <time dateTime={job.at}>{time.format(new Date(job.at))} IST</time>
            {job.attempt > 0 && <span> · Forced rerun #{job.attempt}</span>}
            {model && <span> · {model}</span>}
            {info && <p>{info}</p>}
          </div>
          {live && !readOnly && <StopReviewButton id={id} name={name} jobId={job.id}
            refresh={() => { refresh(); setReload(n => n + 1); }} />}
        </li>;
      })}
    </ol>}
    {(before || page?.nextBefore) && <footer>
      <button type="button" className="btn btn-outline btn-sm" disabled={!before}
        onClick={() => changePage(cursors.slice(0, -1))}>Newer runs</button>
      <button type="button" className="btn btn-outline btn-sm" disabled={!page?.nextBefore}
        onClick={() => { if (page?.nextBefore) changePage([...cursors, page.nextBefore]); }}>Older runs</button>
    </footer>}
  </section>;
}
