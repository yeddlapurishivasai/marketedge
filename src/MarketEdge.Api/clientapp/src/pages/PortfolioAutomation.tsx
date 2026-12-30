import { useEffect, useRef, useState } from 'react';
import type { FormEvent } from 'react';
import { Link } from 'react-router-dom';
import { CircleAlert, LoaderCircle, Moon, Send, Sun } from 'lucide-react';
import type { Market } from '../api';
import { PortfolioNightlyRuns } from './PortfolioNightlyRuns';
import { fetchBrokers, type BrokerAccount } from '../brokersApi';
import { fetchPortfolioCatalog, type PortfolioCatalog } from '../portfolioCatalogApi';
import { getAutomation, requestWatchlist, saveAutomation, type AutomationOutcome, type AutomationSettings,
  type AutomationView, type MonitorRow } from '../portfoliosApi';
import { useTelegramIdentity } from './useTelegramIdentity';

const ist = new Intl.DateTimeFormat('en-IN', {
  day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23', timeZone: 'Asia/Kolkata',
});
const display = (at: string) => `${ist.format(new Date(at))} IST`;
const message = (e: unknown) => e instanceof Error ? e.message : 'Could not update portfolio automation.';

function readSettings(element: HTMLFormElement, version: number): AutomationSettings {
  const form = new FormData(element);
  return {
    version, modelId: String(form.get('model') ?? '') || null,
    budgetUsd: Number(form.get('budget')),
    accountId: String(form.get('account') ?? '') || null,
    autoStart: form.has('autoStart'), nightlyEnabled: form.has('nightly'),
    nightlyTime: String(form.get('time')), destinationIds: form.getAll('destination').map(String),
  };
}

export function PortfolioAutomation({ id, market, disabled, run, online, refresh, canSelectData }: {
  canSelectData: boolean;
  id: string; market: Market; disabled: boolean; run?: MonitorRow; online?: boolean; refresh: () => void;
}) {
  const [state, setState] = useState<AutomationView>();
  const [catalog, setCatalog] = useState<PortfolioCatalog>();
  const telegram = useTelegramIdentity(catalog);
  const [accounts, setAccounts] = useState<BrokerAccount[]>();
  const [error, setError] = useState('');
  const [loadError, setLoadError] = useState('');
  const [notice, setNotice] = useState('');
  const [busy, setBusy] = useState<'save' | 'review'>();
  const [receipt, setReceipt] = useState<AutomationOutcome>();
  const [reviewError, setReviewError] = useState('');
  const [draft, setDraft] = useState<AutomationSettings>();
  const dirty = draft !== undefined;
  const [reload, setReload] = useState(0);
  const active = useRef<AbortController | null>(null);
  const india = market === 'india';

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    active.current = controller;
    const failed = (e: unknown) => { if (!signal.aborted) setLoadError(message(e)); };
    void getAutomation(id, signal).then(value => { if (!signal.aborted) setState(value); }, failed);
    void fetchPortfolioCatalog(signal).then(value => { if (!signal.aborted) setCatalog(value); }, failed);
    if (india && canSelectData) void fetchBrokers(signal).then(value => { if (!signal.aborted) setAccounts(value.accounts); }, failed);
    return () => controller.abort();
  }, [id, india, reload, canSelectData]);

  const savedVersion = state?.settings.version;
  const monitoredVersion = run?.version;
  const reviewChanged = run?.review?.status === 'completed' &&
    (run.review.id !== state?.review?.id || state.review.status !== 'completed');
  useEffect(() => {
    if (busy) return;
    const controller = new AbortController();
    const update = () => {
      void getAutomation(id, controller.signal).then(value => {
        if (controller.signal.aborted) return;
        if (draft && value.settings.version !== draft.version) {
          setLoadError('Settings changed elsewhere. Refresh before saving or running.');
        } else setState(value);
      }, e => { if (!controller.signal.aborted) setLoadError(message(e)); });
    };
    if (savedVersion !== undefined && (reviewChanged || (monitoredVersion !== undefined && monitoredVersion > savedVersion))) update();
    const timer = window.setInterval(update, 15000);
    return () => { controller.abort(); window.clearInterval(timer); };
  }, [id, busy, draft, reload, monitoredVersion, savedVersion, reviewChanged]);

  async function perform(kind: 'save' | 'review', action: () => Promise<string>) {
    if (busy || disabled) return;
    setError('');
    setReviewError('');
    setNotice('');
    setBusy(kind);
    try {
      const text = await action();
      if (!active.current?.signal.aborted) {
        setNotice(text);
        setDraft(undefined);
        setReload(n => n + 1);
        refresh();
      }
    } catch (e) {
      if (kind === 'review') {
        setReviewError(message(e));
        refresh();
      } else setError(message(e));
    } finally { setBusy(undefined); }
  }

  function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!state) return;
    const settings = readSettings(event.currentTarget, state.settings.version);
    void perform('save', async () => {
      const next = await saveAutomation(id, settings);
      setState(next);
      return 'Settings saved.';
    });
  }

  const s = state?.settings;
  const locked = disabled || !!busy;
  const topics = catalog?.destinations.filter(d => d.enabled) ?? [];
  const models = catalog?.models.filter(m => m.enabled) ?? [];
  const review = state?.reviewWindow;
  const model = models.find(m => m.id === (draft ?? s)?.modelId);
  // A poll started before the POST can still describe an older run. Only compare
  // outcomes for this close, preferring the latest server timestamp.
  const outcome = [run?.review, state?.review, receipt]
    .filter((o): o is AutomationOutcome => !!o && o.session === review?.targetSession)
    .sort((a, b) => b.attempt - a.attempt || Date.parse(b.at) - Date.parse(a.at))[0];
  const completed = outcome?.status === 'completed' || !!review?.publishedAt;
  const reviewBusy = outcome?.status === 'queued' || outcome?.status === 'running';
  const force = !!review && !reviewBusy && (completed || outcome?.status === 'stopped' || outcome?.status === 'failed');
  const workerOnline = online ?? state?.workerOnline;

  function runReview(form: HTMLFormElement) {
    if (!s || !review || !model || locked || reviewBusy || !form.reportValidity()) return;
    const settings = dirty ? readSettings(form, s.version) : undefined;
    const forceAttempt = force ? (outcome?.attempt ?? 0) + 1 : undefined;
    if (force) {
      const { budgetUsd, destinationIds } = settings ?? s;
      const notify = destinationIds.length ? ' A successful run will send another Telegram update to the selected topics.' : '';
      if (!window.confirm(`Force a new review of the ${review.asOfSession} close using ${model.name}? `
        + `This is a separate run with a new budget of up to $${budgetUsd}.${notify}`
        + (settings ? ' Your settings will also be saved.' : ''))) return;
    }
    void perform('review', async () => {
      const result = await requestWatchlist(id, s.version, {
        settings, targetSession: review.targetSession, forceAttempt,
      });
      if (!active.current?.signal.aborted) {
        if (result.status === 'already_reviewed')
          setReviewError('A review already completed. Use Run now again to confirm a separate paid review.');
        else setReceipt({ ...result, status: result.status, session: review.targetSession, detail: null, budgetReserved: false });
      }
      return settings ? 'Settings saved.' : '';
    });
  }

  return <section className="portfolio-automation" aria-label="Portfolio automation">
    {(error || loadError) && <div role="alert" className="error-box">{error || loadError}{' '}
      <button type="button" className="btn btn-ghost btn-sm" disabled={locked} onClick={() => {
        setError(''); setLoadError(''); setDraft(undefined); setReload(n => n + 1);
      }}>Refresh</button></div>}
    {notice && <p role="status">{notice}</p>}
    {!state && !loadError && <p role="status">Loading settings...</p>}
    {state && s && <>
      <form key={s.version} onSubmit={save} onChange={event => {
        setDraft(readSettings(event.currentTarget, s.version)); setNotice(''); setReviewError('');
      }}>
        <fieldset className="portfolio-fields automation-grid" disabled={locked || !catalog || (india && canSelectData && !accounts) || reviewBusy}>
          <section className="automation-panel daily-options">
          <h3><Sun size={17} /> Daily simulation</h3>
          <label className="automation-check portfolio-field-wide">
            <input type="checkbox" name="autoStart" defaultChecked={s.autoStart} />Auto-start at market open
          </label>
          {india && canSelectData && <label className="portfolio-field portfolio-field-wide">
            <span className="form-label">Read account · <Link to="/india/brokers">Manage accounts</Link></span>
            <select name="account" className="form-input" defaultValue={s.accountId ?? ''} key={accounts ? 'loaded' : 'loading'}>
              <option value="">Choose an account</option>
              {accounts?.map(a => <option key={a.id} value={a.id} disabled={a.status !== 'connected' && a.id !== s.accountId}>
                {a.label} · {a.broker} {a.maskedId} · {a.status}
              </option>)}
            </select>
          </label>}
          {!india && <p className="portfolio-field-wide portfolio-muted">Market data: Yahoo · Paper only</p>}
          {state.blockers.map(text => <p className="portfolio-muted" key={text}>{text}</p>)}
          </section>
          <section className="automation-panel review-options">
          <div className="automation-row portfolio-field-wide">
            <div><h3><Moon size={17} /> Nightly review</h3>
              {state.nextReview && !dirty && !reviewBusy && !force && <p>Next: {display(state.nextReview)}</p>}
            </div>
          </div>
          <label className="automation-check"><input type="checkbox" name="nightly" defaultChecked={s.nightlyEnabled} />Run nightly</label>
          <label className="portfolio-field"><span className="form-label">Review time (IST)</span>
            <input type="time" name="time" className="form-input" defaultValue={s.nightlyTime} required /></label>
          <label className="portfolio-field portfolio-field-wide"><span className="form-label">Model · <Link to="/models">Manage models</Link></span>
            <select name="model" className="form-input" defaultValue={s.modelId ?? ''} key={catalog ? 'models' : 'loading'}>
              <option value="">Choose a model</option>
              {models.map(m => <option value={m.id} key={m.id}>{m.name}</option>)}
            </select>
          </label>
          <label className="portfolio-field portfolio-field-wide"><span className="form-label">Budget per review (USD)</span>
            <input name="budget" type="number" className="form-input" min="0.000001" max="2147.483647" step="0.000001"
              defaultValue={s.budgetUsd} required /></label>
          <div className="portfolio-field-wide portfolio-muted">
            {state.reviewAvailableAt ? <p>Run now is available after market close at {display(state.reviewAvailableAt)}.</p>
              : !review && <p>Waiting for recent completed market data.</p>}
            {catalog && !model && <p>Choose an enabled model to run a review.</p>}
            {dirty && model && <p>Save &amp; run now saves all changes before requesting a review.</p>}
            {force && <p><strong>Force rerun:</strong> Run now starts a fresh review of the {review.asOfSession} close.
              Each confirmed run has its own budget.</p>}
          </div>
          <div id="review-availability" className="portfolio-field-wide" role="status" aria-atomic="true">
            {busy === 'review' ? <div className="review-feedback"><strong><LoaderCircle size={16} />Requesting review...</strong></div>
              : reviewBusy ? <div className="review-feedback">
                <strong><LoaderCircle size={16} />{outcome.status === 'queued' ? 'Queued' : workerOnline ? 'Review in progress' : 'Not reporting'} · {display(outcome.at)}</strong>
                <p>{!workerOnline ? 'Worker offline. Waiting for a connection.' : outcome.status === 'queued'
                  ? 'Waiting for the worker to start.' : run?.reviewStage ?? 'Preparing the review.'}</p>
              </div> : outcome?.status === 'failed' && <div className="review-feedback is-failed">
                <strong><CircleAlert size={16} />Review failed · {display(outcome.at)}</strong>
                <p>{outcome.detail ?? 'Check the portfolio activity.'}</p>
                {outcome.budgetReserved && <p>The previous run reserved its budget. It will not retry automatically.</p>}
              </div>}
          </div>
          {reviewError && <p className="error-box portfolio-field-wide" role="alert">{reviewError}</p>}
          <button type="button" className="btn btn-outline portfolio-field-wide" aria-describedby="review-availability"
            disabled={!review || !model || reviewBusy || !!loadError}
            onClick={event => { if (event.currentTarget.form) runReview(event.currentTarget.form); }}>
            {dirty ? 'Save & run now' : 'Run now'}
          </button>
          </section>
          <section className="automation-panel topic-options">
            <h3><Send size={17} /> Telegram <small><Link to="/telegram">Manage topics</Link></small></h3>
            {catalog?.botConfigured && <p role="status">{telegram.bot}</p>}
            <p className="portfolio-muted">Optional. Each selected topic receives the same messages.</p>
            {topics.map(d => <label className="automation-check" key={d.id}>
              <input type="checkbox" name="destination" value={d.id} defaultChecked={s.destinationIds.includes(d.id)} />
              {telegram.group(d)} · {d.name} · Topic {d.messageThreadId}
            </label>)}
            {catalog && s.destinationIds.some(dest => !topics.some(t => t.id === dest)) &&
              <p role="alert">An unavailable topic will be disconnected on save.</p>}
          </section>
          <div className="automation-save portfolio-field-wide">
          <p className="portfolio-muted">Saving with auto-start on also starts checks during market hours unless stopped today.
            Nightly reviews can spend up to the saved budget, even when daily trading is off.</p>
          <button type="submit" className="btn btn-primary">Save settings</button>
          </div>
        </fieldset>
      </form>
    </>}
    <PortfolioNightlyRuns id={id} name={run?.name ?? 'this portfolio'} latest={outcome ?? run?.review ?? state?.review}
      stage={run?.reviewStage} online={workerOnline} refresh={refresh} />
  </section>;
}
