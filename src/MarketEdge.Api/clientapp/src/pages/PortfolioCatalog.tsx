import { useEffect, useState, type FormEvent } from 'react';
import { Plus, RefreshCw } from 'lucide-react';
import { useAuth } from '../auth/AuthProvider';
import {
  confirmPortfolioTopic, disablePortfolioTopic, fetchPortfolioCatalog, savePortfolioBot,
  savePortfolioModel, testPortfolioTopic,
  type CatalogDestination, type CatalogModel, type CatalogTopic, type CatalogTopicTest, type PortfolioCatalog,
} from '../portfolioCatalogApi';
import { parseTopicLink } from '../telegramTopicLink';
import { useTelegramIdentity } from './useTelegramIdentity';
import './PortfolioCatalog.css';

type Page = 'Models' | 'Telegram';
type Actions = {
  busy: boolean;
  run: <T>(action: () => Promise<T>, after?: (result: T) => void) => Promise<void>;
};
type CatalogProps = Actions & { catalog: PortfolioCatalog };

export function ModelsPage() { return <SharedPage page="Models" />; }
export function TelegramPage() { return <SharedPage page="Telegram" />; }

function SharedPage({ page }: { page: Page }) {
  const auth = useAuth();
  return <main className="portfolio-catalog">
    <h1 className="page-title">{page}</h1>
    <p>Shared across India and US paper portfolios. Changes affect everyone in your organization.</p>
    {auth.enabled && auth.accountId ? <Catalog key={auth.accountId} page={page} />
      : <p role="alert">Sign in with your organization account to manage shared settings.</p>}
  </main>;
}

function Catalog({ page }: { page: Page }) {
  const [catalog, setCatalog] = useState<PortfolioCatalog>();
  const [revision, setRevision] = useState(0);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [saved, setSaved] = useState(false);
  const message = (error: unknown) => error instanceof Error ? error.message : 'Shared settings are unavailable.';

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    void fetchPortfolioCatalog(signal).then(data => {
      if (!signal.aborted) setCatalog(data);
    }, reason => { if (!signal.aborted) setError(message(reason)); });
    return () => controller.abort();
  }, [revision]);

  function refresh(saved = false) {
    setCatalog(undefined);
    setError('');
    setSaved(saved);
    setRevision(v => v + 1);
  }

  async function run<T>(action: () => Promise<T>, after?: (result: T) => void) {
    setBusy(true);
    setError('');
    setSaved(false);
    try {
      const result = await action();
      if (after) after(result);
      else refresh(true);
    } catch (reason) { setError(message(reason)); }
    finally { setBusy(false); }
  }

  return <>
    <div className="catalog-row">
      <span role="status">{busy ? 'Working…' : saved ? 'Changes saved.' : !catalog && !error ? 'Loading…' : ''}</span>
      <button className="btn btn-outline btn-sm" disabled={busy || (!catalog && !error)} onClick={() => refresh()}>
        <RefreshCw size={14} /> Refresh
      </button>
    </div>
    {error && <p role="alert">{error}</p>}
    {catalog && (page === 'Models' ? <Models catalog={catalog} busy={busy} run={run} />
      : <Telegram catalog={catalog} busy={busy} run={run} />)}
  </>;
}

function Models({ catalog, busy, run }: CatalogProps) {
  const [editor, setEditor] = useState<CatalogModel | null>();
  const locked = busy || editor !== undefined;
  return <section>
    <div className="catalog-row">
      <h2>Azure Foundry deployments</h2>
      <button className="btn btn-outline btn-sm" disabled={locked} onClick={() => setEditor(null)}>
        <Plus size={15} /> Add model
      </button>
    </div>
    <p>Use a saved deployment for nightly watchlist reviews. Disabling it blocks future reviews that use it.</p>
    {editor !== undefined && <ModelEditor model={editor} busy={busy} run={run} close={() => setEditor(undefined)} />}
    {!catalog.models.length && editor === undefined && <p>No models configured.</p>}
    {catalog.models.map(model => <div key={model.id} className="catalog-row catalog-entry">
      <div>
        <strong>{model.name}</strong> · {model.enabled ? 'Enabled' : 'Disabled'}
        <p>{model.deployment} · {model.keyConfigured ? 'Key saved' : 'Key required'}</p>
        <p>{model.endpoint}</p>
      </div>
      <div className="catalog-actions">
        <button className="btn btn-outline btn-sm" disabled={locked} onClick={() => setEditor(model)}>Edit</button>
        <button className="btn btn-outline btn-sm" disabled={locked} onClick={() => {
          if (!model.enabled || confirm(`Disable ${model.name} for all users?`))
            void run(() => savePortfolioModel({ ...model, enabled: !model.enabled }));
        }}>{model.enabled ? 'Disable' : 'Enable'}</button>
      </div>
    </div>)}
  </section>;
}

function ModelEditor({ model, busy, run, close }: Actions & { model: CatalogModel | null; close: () => void }) {
  const [endpoint, setEndpoint] = useState(model?.endpoint ?? '');
  const needsKey = !model?.keyConfigured || endpoint.trim() !== model.endpoint;
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const data = new FormData(event.currentTarget);
    void run(() => savePortfolioModel({
      id: model?.id ?? null, version: model?.version ?? 0, enabled: model?.enabled ?? true,
      name: String(data.get('name')).trim(), deployment: String(data.get('deployment')).trim(),
      baseModel: String(data.get('baseModel')).trim() || null,
      endpoint: endpoint.trim(), apiKey: String(data.get('apiKey')),
      inputRate: Number(data.get('inputRate')), outputRate: Number(data.get('outputRate')),
      contextTokens: Number(data.get('contextTokens')), outputTokens: Number(data.get('outputTokens')),
    }));
  }
  return <form onSubmit={submit} autoComplete="off">
    <fieldset disabled={busy}>
      <legend>{model ? 'Edit model' : 'Add model'}</legend>
      <div className="catalog-grid">
        <label>Name<input className="form-input" name="name" defaultValue={model?.name} maxLength={120} required /></label>
        <label>Deployment<input className="form-input" name="deployment" defaultValue={model?.deployment} maxLength={120} required /></label>
      </div>
      <label>HTTPS Responses endpoint
        <input className="form-input" type="url" value={endpoint} onChange={e => setEndpoint(e.target.value)}
          maxLength={512} placeholder="https://resource.openai.azure.com/openai/v1/responses" required />
      </label>
      <label>API key
        <input className="form-input" name="apiKey" type="password" autoComplete="new-password" maxLength={1024} required={needsKey}
          placeholder={needsKey ? 'Enter a key for this endpoint' : 'Leave blank to keep the saved key'} />
      </label>
      <details open={!model}>
        <summary>Advanced · pricing and token limits</summary>
        <label>Base model if the deployment uses an alias
          <input className="form-input" name="baseModel" defaultValue={model?.baseModel ?? ''} maxLength={120} placeholder="e.g. gpt-5-mini" />
        </label>
        <p>Supports GPT-6.3 Astra (gpt-6.3-astra), GPT-6 Sol, GPT-5, GPT-4.1, GPT-4o, o1, o3 and o4-mini.
          Leave Base model blank if Deployment is already the model ID.</p>
        <p>Use the deployment’s uncached rates in USD per million tokens. These values determine the review budget check.</p>
        <div className="catalog-grid">
          <label>Input USD / million<input className="form-input" type="number" name="inputRate" step="0.000001" min="0.000001"
            required defaultValue={model?.inputRate} /></label>
          <label>Output USD / million<input className="form-input" type="number" name="outputRate" step="0.000001" min="0.000001"
            required defaultValue={model?.outputRate} /></label>
          <label>Context tokens<input className="form-input" type="number" name="contextTokens" required min={17}
            defaultValue={model?.contextTokens ?? 64000} /></label>
          <label>Max output tokens<input className="form-input" type="number" name="outputTokens" required min={16}
            defaultValue={model?.outputTokens ?? 2048} /></label>
        </div>
      </details>
      <div className="catalog-actions">
        <button className="btn btn-primary" type="submit">Save model</button>
        <button className="btn btn-outline" type="button" onClick={close}>Cancel</button>
      </div>
    </fieldset>
  </form>;
}

function Telegram({ catalog, busy, run }: CatalogProps) {
  const identity = useTelegramIdentity(catalog);
  const [botEditor, setBotEditor] = useState(!catalog.botConfigured);
  const [editor, setEditor] = useState<CatalogDestination | null>();
  const locked = busy || botEditor || editor !== undefined;
  function saveBot(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (catalog.botConfigured && !confirm('Replace the shared bot? All destinations will need a new test before delivery resumes.')) return;
    const token = String(new FormData(event.currentTarget).get('token'));
    void run(() => savePortfolioBot(catalog.botVersion, token));
  }
  return <>
    <section>
      <div className="catalog-row">
        <h2>Outbound bot</h2>
        {!botEditor && <button className="btn btn-outline btn-sm" disabled={locked} onClick={() => setBotEditor(true)}>Replace token</button>}
      </div>
      {catalog.botConfigured && <strong role="status">{identity.bot}</strong>}
      <p>{catalog.botConfigured ? 'Token saved. Replacing it disables all destinations until tested again.'
        : 'Save one Telegram bot token to send paper portfolio updates.'}</p>
      {botEditor && <form onSubmit={saveBot} autoComplete="off">
        <fieldset disabled={busy}>
          <label>Bot token<input className="form-input" type="password" name="token" required autoComplete="new-password" maxLength={145} /></label>
          <div className="catalog-actions">
            <button className="btn btn-primary" type="submit">Save bot</button>
            {catalog.botConfigured && <button className="btn btn-outline" type="button" onClick={() => setBotEditor(false)}>Cancel</button>}
          </div>
        </fieldset>
      </form>}
    </section>
    <section>
      <div className="catalog-row">
        <h2>Destinations</h2>
        <button className="btn btn-outline btn-sm" disabled={locked || !catalog.botConfigured} onClick={() => setEditor(null)}>
          <Plus size={15} /> Add destination
        </button>
      </div>
      <p>Add the bot to a private group with Topics enabled and allow it to post.
        Group members can read updates from every portfolio using the destination.</p>
      {editor !== undefined && <TopicEditor topic={editor} botVersion={catalog.botVersion} busy={busy} run={run} close={() => setEditor(undefined)} />}
      {!catalog.destinations.length && editor === undefined && <p>No destinations configured.</p>}
      {catalog.destinations.map(topic => <div key={topic.id} className="catalog-row catalog-entry">
        <div>
          <strong>{identity.group(topic)}</strong> · {topic.enabled ? 'Enabled' : 'Disabled'}
          <p>{topic.name} · Topic {topic.messageThreadId} · Group ID {topic.chatId}</p>
        </div>
        <div className="catalog-actions">
          <button className="btn btn-outline btn-sm" disabled={locked} onClick={() => setEditor(topic)}>
            {topic.enabled ? 'Edit' : 'Test and enable'}
          </button>
          {topic.enabled && <button className="btn btn-outline btn-sm" disabled={locked} onClick={() => {
            if (confirm(`Disable ${topic.name} · topic ${topic.messageThreadId} for all users?`)) void run(() => disablePortfolioTopic(topic));
          }}>Disable</button>}
        </div>
      </div>)}
    </section>
  </>;
}

function TopicEditor({ topic, botVersion, busy, run, close }: Actions & {
  topic: CatalogDestination | null; botVersion: number; close: () => void;
}) {
  const [name, setName] = useState(topic?.name ?? '');
  const [link, setLink] = useState(topic ? `https://t.me/c/${topic.chatId.slice(4)}/${topic.messageThreadId}` : '');
  const [tested, setTested] = useState<{ target: CatalogTopic; proof: CatalogTopicTest }>();
  const [expired, setExpired] = useState(false);
  const parsed = parseTopicLink(link);

  useEffect(() => {
    if (!tested) return;
    const timer = setTimeout(() => setExpired(true), Math.max(0, Date.parse(tested.proof.expiresAt) - Date.now()));
    return () => clearTimeout(timer);
  }, [tested]);

  function test(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!parsed || !name.trim() || busy) return;
    const target = { ...parsed, botVersion, id: topic?.id ?? null, version: topic?.version ?? 0, name: name.trim() };
    setTested(undefined);
    setExpired(false);
    void run(() => testPortfolioTopic(target), proof => setTested({ target, proof }));
  }
  return <form onSubmit={test}>
    <fieldset disabled={busy}>
      <legend>{topic ? 'Edit destination' : 'Add destination'}</legend>
      <label>Destination label<input className="form-input" required maxLength={120} value={name}
        onChange={e => { setName(e.target.value); setTested(undefined); }} /></label>
      <label>Private topic link
        <input type="url" className="form-input" required autoComplete="off" maxLength={160} value={link}
          onChange={e => { setLink(e.target.value); setTested(undefined); }} placeholder="https://t.me/c/1234567890/42" />
      </label>
      {link && !parsed && <p role="alert">Use a private t.me/c/ topic link, not General or an invite link.</p>}
      {tested && <p role="status">{expired ? 'Test expired. Send another test before saving.'
        : `Check group ${tested.target.chatId}, topic ${tested.target.messageThreadId}. Confirm only if the test arrived in the intended topic.`}</p>}
      <div className="catalog-actions">
        {tested && !expired && <button type="button" className="btn btn-primary"
          onClick={() => void run(() => confirmPortfolioTopic(tested.target, tested.proof.receipt))}>I saw the test — save destination</button>}
        <button type="submit" className="btn btn-outline" disabled={!parsed || !name.trim()}>Send test message</button>
        <button type="button" className="btn btn-outline" onClick={close}>Cancel</button>
      </div>
    </fieldset>
  </form>;
}
