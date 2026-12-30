import { useState, type FormEvent } from 'react';
import { Link } from 'react-router-dom';
import { Send, Settings2 } from 'lucide-react';
import type { Market } from '../api';
import { fetchBrokers } from '../brokersApi';
import type { CatalogModel, PortfolioCatalog } from '../portfolioCatalogApi';
import type { ScalpSettings } from '../portfoliosApi';
import { initialChoice, modelProblem, selectedModel, type ModelChoice } from '../scalpingDisplay';
import { useScalpRead } from './useScalpRead';

export function ScalpModelPicker({ models, choice, change }: {
  models: CatalogModel[]; choice: ModelChoice; change: (next: ModelChoice) => void;
}) {
  const model = models.find(m => m.id === choice.modelId);
  const changed = model && model.version !== choice.modelVersion;
  const missing = choice.modelId && !model;
  return <div className="portfolio-field">
    <div className="scalp-row">
      <label className="form-label" htmlFor="scalp-model">Model</label>
      <Link to="/models">Manage models</Link>
    </div>
    <select className="form-input" id="scalp-model" required value={changed || missing ? 'unavailable' : choice.modelId}
      onChange={event => {
        const selected = models.find(m => m.id === event.target.value);
        change({ modelId: selected?.id ?? '', modelVersion: selected?.version ?? 0 });
      }}>
      <option value="">Choose a model</option>
      {missing && <option value="unavailable" disabled>Saved model · no longer listed</option>}
      {changed && <option value="unavailable" disabled>{model.name} · version changed</option>}
      {models.map(item => {
        const problem = modelProblem(item);
        return <option key={item.id} value={item.id} disabled={!!problem}>
          {item.name}{problem && ` · ${problem}`}
        </option>;
      })}
    </select>
    {model && !changed && !modelProblem(model)
      ? <small>{model.baseModel ?? model.deployment} · v{model.version} · USD {model.inputRate} in / {model.outputRate} out per million tokens</small>
      : <small role="status">Select an available model to continue. No automatic fallback.</small>}
  </div>;
}

export function ReviewBudget({ label, value, onChange, required = true }: {
  label: string; value?: number; onChange?: (value: string) => void; required?: boolean;
}) {
  return <label className="portfolio-field">
    <span className="form-label">{label} (USD)</span>
    <input type="number" className="form-input" name="budget" min="0.000001" step="0.000001" max="2147.483647"
      required={required} defaultValue={value} onChange={e => onChange?.(e.target.value)} />
  </label>;
}

export function ScalpSettingsForm({ saved, catalog, market, disabled, refreshVersion, onSave, reset, canSelectData = true }: {
  canSelectData?: boolean;
  saved: ScalpSettings | null; catalog: PortfolioCatalog; market: Market; disabled: boolean; refreshVersion: number;
  onSave: (data: ScalpSettings) => void; reset: () => void;
}) {
  const india = market === 'india';
  const accounts = useScalpRead(fetchBrokers, 30000, refreshVersion, !india || !canSelectData);
  const [initial] = useState(saved);
  const [choice, setChoice] = useState(() => initialChoice(catalog.models, initial));
  const [accountId, setAccountId] = useState(initial?.accountId ?? '');
  const [ids, setIds] = useState(initial?.destinationIds ?? []);
  const model = selectedModel(catalog.models, choice);
  const account = accounts.data?.accounts.find(a => a.id === accountId);
  const topics = catalog.destinations.filter(topic => topic.enabled);
  const stale = initial?.version !== saved?.version;
  const unavailable = ids.some(id => !topics.some(topic => topic.id === id));
  const locked = disabled || stale || !model || unavailable || (india && canSelectData && (account?.status !== 'connected' || !!accounts.error));
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (locked) return;
    const fields = new FormData(event.currentTarget);
    onSave({
      version: initial?.version ?? 0, ...choice, budgetUsd: Number(fields.get('budget')),
      autoStart: fields.get('autoStart') === 'yes', destinationIds: ids,
      accountId: india && canSelectData ? accountId : null, lots: india ? Number(fields.get('lots')) : 1,
    });
  }
  return <form onSubmit={submit} className="scalp-panel">
    <h3><Settings2 size={17} />Daily settings</h3>
    <p>Only entries use model review. The daily cap covers both setups. Exits do not depend on a model.</p>
    <fieldset className="portfolio-fields scalp-fields" disabled={disabled}>
      <ScalpModelPicker models={catalog.models} choice={choice} change={setChoice} />
      <ReviewBudget label="Daily budget" value={initial?.budgetUsd} />
      <label className="portfolio-field">
        <span className="form-label">Auto-start</span>
        <select className="form-input" name="autoStart" required defaultValue={initial ? initial.autoStart ? 'yes' : 'no' : ''}>
          <option value="">Choose when to start</option>
          <option value="no">Manual start only</option>
          <option value="yes">Start at market open</option>
        </select>
      </label>
      {india && <>
        {canSelectData && <div className="portfolio-field">
          <div className="scalp-row">
            <label className="form-label" htmlFor="scalp-account">Read account</label>
            <Link to="/india/brokers">Manage accounts</Link>
          </div>
          <select className="form-input" id="scalp-account" required value={accountId} onChange={e => setAccountId(e.target.value)}>
            <option value="">Select a read account</option>
            {accountId && !account && <option disabled value={accountId}>Saved account unavailable</option>}
            {accounts.data?.accounts.map(a => <option key={a.id} value={a.id} disabled={a.status !== 'connected'}>
              {a.label} · {a.broker} {a.maskedId} · {a.status}
            </option>)}
          </select>
          {accounts.error ? <small role="alert">{accounts.error} <button type="button" onClick={accounts.refresh} className="btn btn-outline btn-sm">Retry</button></small>
            : <small>Read-only spot and option data. No automatic switching.</small>}
        </div>}
        <label className="portfolio-field">
          <span className="form-label">Option lots</span>
          <input className="form-input" type="number" name="lots" step={1} min={1} required defaultValue={initial?.lots ?? 1} />
          <small>One long ATM contract type per entry. Unfunded entries stay points-only.</small>
        </label>
      </>}
      <div className="portfolio-field-wide">
        <div className="scalp-row">
          <h3><Send size={16} />Daily Telegram topics · optional</h3>
          <Link to="/telegram">Manage topics</Link>
        </div>
        {!topics.length && <p>No verified topics. You can save without notifications.</p>}
        <div className="scalp-topics">
          {topics.map(d => <label className="scalp-check" key={d.id}>
            <input type="checkbox" checked={ids.includes(d.id)}
              onChange={e => setIds(e.target.checked ? [...ids, d.id] : ids.filter(id => id !== d.id))} />
            {d.name} · thread {d.messageThreadId}
          </label>)}
        </div>
        {unavailable && <p role="alert">A topic is no longer verified. <button type="button" className="btn btn-outline btn-sm"
          onClick={() => setIds(ids.filter(id => topics.some(d => d.id === id)))}>Remove unavailable topics</button></p>}
      </div>
    </fieldset>
    {stale && <p role="alert">Settings changed elsewhere. Discard this draft to reload the saved version.</p>}
    <div className="portfolio-actions">
      <button type="submit" className="btn btn-primary" disabled={locked}>Save settings</button>
      <button type="button" className="btn btn-outline" disabled={disabled} onClick={reset}>Discard draft</button>
    </div>
  </form>;
}
