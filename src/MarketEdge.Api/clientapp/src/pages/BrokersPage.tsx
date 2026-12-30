import { useEffect, useState, type FormEvent } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { ChevronLeft, Plus, RefreshCw } from 'lucide-react';
import { useAuth } from '../auth/AuthProvider';
import { disconnect, fetchBrokers, login, removeAccount, saveAccount, setDataDefault } from '../brokersApi';
import type { Broker, BrokerAccount, BrokerList } from '../brokersApi';
import './BrokersPage.css';

const providers = { zerodha: 'Zerodha', sahi: 'Sahi' };
const statuses = { 'setup-required': 'Setup required', disconnected: 'Disconnected', connected: 'Connected', 'relogin-required': 'Login required' };
const expiry = new Intl.DateTimeFormat('en-IN', { timeZone: 'Asia/Kolkata', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
const message = (error: unknown) => error instanceof Error ? error.message : 'Broker request failed.';
type Editor = { broker: Broker; account?: BrokerAccount };

export default function BrokersPage() {
  const auth = useAuth();
  return <main className="broker-page">
    <Link className="back-link" to="/india"><ChevronLeft size={16} /> Indian Market</Link>
    <h1 className="page-title">Broker Login</h1>
    {auth.enabled && auth.accountId ? <Accounts key={auth.accountId} /> :
      <p role="alert">Sign in to MarketEdge to manage broker accounts. Microsoft authentication must be enabled.</p>}
  </main>;
}

function Accounts() {
  const [params, setParams] = useSearchParams();
  const [data, setData] = useState<BrokerList>();
  const [editor, setEditor] = useState<Editor>();
  const [busy, setBusy] = useState(false);
  const [revision, setRevision] = useState(0);
  const [error, setError] = useState(() => {
    switch (params.get('login')) {
      case 'failed': return 'Zerodha login failed or expired. Check your app details and start a new login.';
      case 'conflict': return 'Account changed, already linked or mismatched. Log in with the intended Zerodha account.';
      default: return '';
    }
  });
  const refresh = () => setRevision(v => v + 1);

  useEffect(() => {
    if (params.has('login')) setParams({}, { replace: true });
  }, [params, setParams]);

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    void fetchBrokers(signal).then(value => {
      if (!signal.aborted) setData(value);
    }, reason => {
      if (!signal.aborted) { setData(undefined); setError(message(reason)); }
    });
    return () => controller.abort();
  }, [revision]);

  useEffect(() => {
    const deadlines = data?.accounts.flatMap(a => a.status === 'connected' && a.expiresAt ? [Date.parse(a.expiresAt)] : []) ?? [];
    const delay = Math.min(...deadlines) - Date.now();
    const timer = deadlines.length ? window.setTimeout(refresh, delay > 0 ? delay + 500 : 30000) : undefined;
    window.addEventListener('focus', refresh);
    return () => { window.clearTimeout(timer); window.removeEventListener('focus', refresh); };
  }, [data]);

  async function run(action: () => Promise<unknown>) {
    setBusy(true);
    setError('');
    try {
      await action();
      setEditor(undefined);
      refresh();
    } catch (e) { setError(message(e)); }
    finally { setBusy(false); }
  }

  function save(event: FormEvent<HTMLFormElement>, edit: Editor) {
    event.preventDefault();
    const fields = new FormData(event.currentTarget);
    const setup = {
      broker: edit.broker, label: String(fields.get('label')).trim(), keyId: String(fields.get('keyId')).trim(),
      secret: String(fields.get('secret')), usesTotp: fields.get('type') === 'totp',
    };
    void run(() => saveAccount(setup, edit.account?.id));
  }

  return <>
    <div className="broker-row">
      <p>Link your own accounts here. Login and Use for data never start trading.
        Select an account and Start Live separately in the NIFTY portfolio's Execution tab.</p>
      <button className="btn btn-outline btn-sm" disabled={busy} onClick={() => { setError(''); refresh(); }}>
        <RefreshCw size={14} /> Refresh
      </button>
    </div>
    {error && <p role="alert" className="broker-error">{error}</p>}
    {!data && !error && <p role="status">Loading accounts...</p>}
    {data && !data.accounts.some(a => a.isDataDefault) && <p>
      {data.accounts.some(a => a.status === 'connected')
        ? 'Select Use for data on a connected account to make it the default.'
        : 'Connect an account to use it for data.'}
    </p>}
    {data && (['zerodha', 'sahi'] as const).map(broker => {
      const accounts = data.accounts.filter(a => a.broker === broker);
      const kite = broker === 'zerodha';
      const showSetup = editor?.broker === broker || !accounts.length || accounts.some(a => a.status !== 'connected');
      return <section key={broker} className="broker-panel" aria-label={providers[broker]}>
        <div className="broker-row">
          <h2>{providers[broker]}</h2>
          <button className="btn btn-outline btn-sm" disabled={busy || !!editor} onClick={() => setEditor({ broker })}>
            <Plus size={15} /> Add {providers[broker]} account
          </button>
        </div>
        {showSetup && (kite ? <p>Use Kite Connect for Zerodha accounts. {data.kiteRedirectUrl
          ? <>Register this redirect URL for each app: <code>{data.kiteRedirectUrl}</code></>
          : 'The server administrator must configure the Kite redirect URL before login.'}</p>
          : <p>Use a key with profile.read and marketdata.read. Approve a Regular key on the Sahi dashboard each day or enter a code for a TOTP key.</p>)}
        {editor?.broker === broker && <form className="broker-editor" onSubmit={e => save(e, editor)} autoComplete="off">
          <label>Account label<input className="form-input" name="label" required maxLength={80} defaultValue={editor.account?.label} /></label>
          {!kite && <label>Key type<select className="form-select" name="type" defaultValue={editor.account?.usesTotp ? 'totp' : 'regular'}>
            <option value="regular">Regular</option><option value="totp">TOTP</option>
          </select></label>}
          <label>API key<input className="form-input" name="keyId" required maxLength={512} autoComplete="off"
            placeholder={kite ? undefined : 'Starts with pk_'} /></label>
          <label>API secret<input className="form-input" name="secret" type="password" required maxLength={512} autoComplete="new-password"
            placeholder={kite ? undefined : 'Starts with sahi_sk_'} /></label>
          <div className="broker-actions">
            <button className="btn btn-primary" disabled={busy}>{editor.account ? 'Replace credentials' : 'Save account'}</button>
            <button type="button" className="btn btn-ghost" disabled={busy} onClick={() => setEditor(undefined)}>Cancel</button>
          </div>
          {editor.account && <p>Replacing credentials disconnects this account. Log in again with the same broker ID.</p>}
        </form>}
        {!accounts.length && !editor && <p>No accounts added.</p>}
        {accounts.map(a => <article key={a.id} className="broker-row broker-account">
          <div>
            <strong>{a.label} {a.maskedId}</strong>
            {a.isDataDefault && <span className="broker-default">Data default</span>}
            <p><b className={a.status === 'connected' ? 'broker-connected' : ''}>{statuses[a.status]}</b>
              {!kite && (a.usesTotp ? ' / TOTP' : ' / Regular')}
              {a.status === 'connected' && a.expiresAt && ` / Expires ${expiry.format(new Date(a.expiresAt))} IST`}
            </p>
          </div>
          <fieldset className="broker-actions" disabled={busy || !!editor}>
            {(a.status === 'disconnected' || a.status === 'relogin-required') && <form className="broker-actions" onSubmit={e => {
              e.preventDefault();
              const form = new FormData(e.currentTarget);
              const code = form.get('code');
              e.currentTarget.reset();
              void run(() => login(a, typeof code === 'string' ? code : undefined, form.has('allowOrders')));
            }}>
              {!kite && data.sahiOrderAccountId === a.id && <label>
                <input type="checkbox" name="allowOrders" /> Allow Sahi order access for this login
                <small> Requires orders.read, orders.write, funds.read and positions.read. Start Live separately.</small>
              </label>}
              {a.usesTotp && <input aria-label={`Authenticator code for ${a.label}`} className="form-input broker-code"
                name="code" type="password" inputMode="numeric" pattern="[0-9]{6}" required maxLength={6} placeholder="6-digit code" autoComplete="one-time-code" />}
              <button className="btn btn-primary btn-sm" disabled={kite && !data.kiteRedirectUrl}>{a.maskedId ? 'Re-login' : 'Connect'}</button>
            </form>}
            {a.status === 'connected' && <>
              {!a.isDataDefault && <button className="btn btn-outline btn-sm" onClick={() => void run(() => setDataDefault(a.id))}>Use for data</button>}
              <button className="btn btn-outline btn-sm" onClick={() => void run(() => disconnect(a.id))}>Disconnect</button>
            </>}
            <button className="btn btn-ghost btn-sm" onClick={() => setEditor({ broker, account: a })}>{a.status === 'setup-required' ? 'Set up' : 'Edit'}</button>
            <button className="btn btn-ghost btn-sm" onClick={() => {
              if (window.confirm(`Remove ${a.label} and its saved credentials?`)) void run(() => removeAccount(a.id));
            }}>Remove</button>
          </fieldset>
        </article>)}
      </section>;
    })}
    <p>Signing out of MarketEdge does not disconnect brokers. Authorized jobs can use the session until expiry or disconnect.</p>
  </>;
}
