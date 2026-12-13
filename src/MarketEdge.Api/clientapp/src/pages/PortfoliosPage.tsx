import { useCallback, useEffect, useRef, useState } from 'react';
import type { FormEvent, KeyboardEvent, ReactNode } from 'react';
import { Link, Navigate, useLocation, useNavigate, useParams, useSearchParams } from 'react-router-dom';
import { Activity, ArrowLeftRight, Briefcase, ChevronDown, ChevronLeft, ListChecks, Pencil, Plus, RefreshCw, Settings2, X } from 'lucide-react';
import type { Market } from '../api';
import {
  adjustPortfolioCapital, archivePortfolio, cancelPortfolioCommand, closePortfolioPosition, createPortfolio,
  fetchPortfolio, fetchPortfolios, PortfolioApiError, recordPortfolioClose, removePortfolioWatchItem, savePortfolioSettings,
  voidPortfolioPosition,
} from '../portfoliosApi';
import type { PaperCloseObservation, PortfolioId, PortfolioPosition, PortfolioSettingsRequest, PortfolioSummary } from '../portfoliosApi';
import { capitalEdit, displayMarket, displayTime, isActiveWatchItem, isOpenPosition, isPortfolioMarket,
  isPortfolioStrategy, portfolioStrategies, portfolioLink, portfolioMoneyLimit, moneyFormatter } from '../portfolioDisplay';
import { PortfolioHistory, PortfolioMetrics } from './PortfolioHistory';
import { PortfolioScheduleSettings } from './PortfolioScheduleSettings';
import { PortfolioCalendarSettings } from './PortfolioCalendarSettings';
import { PortfolioTelegramSettings } from './PortfolioTelegramSettings';
import { PortfolioSettingsNavigation } from './PortfolioSettingsNavigation';
import './PortfoliosPage.css';
import './PortfolioOperations.css';

function messageOf(error: unknown) {
  return error instanceof Error ? error.message : 'The portfolio request could not be completed.';
}

function usePortfolioQuery<T>(read: (signal: AbortSignal) => Promise<T>) {
  const [query, setQuery] = useState<{ data?: T; error?: string; loading: boolean }>({ loading: true });
  const [version, setVersion] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    void read(controller.signal).then(data => {
      if (!controller.signal.aborted) setQuery({ data, loading: false });
    }, error => {
      if (!controller.signal.aborted) {
        setQuery(previous => ({ ...previous, error: messageOf(error), loading: false }));
      }
    });
    return () => controller.abort();
  }, [read, version]);

  const refresh = () => {
    setQuery(previous => ({ ...previous, error: undefined, loading: true }));
    setVersion(previous => previous + 1);
  };
  return { ...query, refresh };
}

function useMounted() {
  const mounted = useRef(false);
  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);
  return mounted;
}

function RefreshButton({ loading, disabled, refresh }: { loading: boolean; disabled?: boolean; refresh: () => void }) {
  return <button type="button" className="btn btn-ghost portfolio-refresh" disabled={loading || disabled} onClick={refresh}
    aria-label={loading ? 'Refreshing portfolio' : 'Refresh portfolio'} title="Refresh portfolio">
    <RefreshCw size={16} aria-hidden="true" />
  </button>;
}

function PortfolioStatus({ portfolio }: { portfolio: PortfolioSummary }) {
  return <span className="badge portfolio-status">
    {portfolio.archived ? 'Archived' : 'Active'}
  </span>;
}

type SettingsFields = Omit<PortfolioSettingsRequest, 'revision'>;

function PortfolioFields({ portfolio, focusName }: { portfolio?: PortfolioSummary; focusName?: boolean }) {
  return <>
    <label className="portfolio-field">
      <span className="form-label">Name</span>
      <input className="form-input" name="name" defaultValue={portfolio?.name} maxLength={120} required
        data-dialog-focus={focusName ? '' : undefined} />
    </label>
    <label className="portfolio-field">
      <span className="form-label">Model alias</span>
      <input className="form-input" name="modelAlias" defaultValue={portfolio?.modelAlias} maxLength={120} required />
    </label>
    <label className="portfolio-field">
      <span className="form-label">Maximum position allocation (%)</span>
      <input className="form-input" name="maxPositionAllocationPct" type="number" min={5} max={20} step={1}
        defaultValue={portfolio?.maxPositionAllocationPct ?? 20} required />
      <small>Long Swing caps each position at this maximum; confidence and verified market regime may lower it. Planned loss at the initial stop remains at most 2% of equity per position; actual losses can exceed that on gaps.</small>
    </label>
    <label className="portfolio-field portfolio-field-wide">
      <span className="form-label">Watchlist preferences (optional)</span>
      <textarea className="form-input" name="instructions" rows={4} defaultValue={portfolio?.instructions} maxLength={4000}
        placeholder="For example: favor liquid stocks with clear pivots." />
    </label>
  </>;
}

function readSettings(form: FormData): SettingsFields | undefined {
  const name = String(form.get('name') ?? '').trim();
  const modelAlias = String(form.get('modelAlias') ?? '').trim();
  const instructions = String(form.get('instructions') ?? '').trim();
  const maxPositionAllocationPct = Number(form.get('maxPositionAllocationPct'));
  if (!name || !modelAlias || !Number.isInteger(maxPositionAllocationPct)
    || maxPositionAllocationPct < 5 || maxPositionAllocationPct > 20) return undefined;
  return { name, modelAlias, instructions, maxPositionAllocationPct };
}

function readAmount(form: FormData, field: string) {
  const amount = Number(form.get(field));
  return Number.isFinite(amount) && amount !== 0 ? amount : undefined;
}

function PortfolioDialog({ title, onClose, children, busy }: {
  title: string; onClose: () => void; children: ReactNode; busy?: boolean;
}) {
  const ref = useRef<HTMLDialogElement>(null);
  const dismiss = (event: { preventDefault: () => void }) => {
    event.preventDefault();
    if (!busy) onClose();
  };
  useEffect(() => {
    const dialog = ref.current;
    dialog?.showModal();
    dialog?.querySelector<HTMLElement>('[data-dialog-focus]')?.focus();
    return () => { if (dialog?.open) dialog.close(); };
  }, []);

  return <dialog ref={ref} className="portfolio-dialog" aria-labelledby="portfolio-dialog-title"
    onCancel={dismiss} onKeyDown={event => { if (event.key === 'Escape') dismiss(event); }}>
    <header className="portfolio-dialog-header">
      <h2 id="portfolio-dialog-title">{title}</h2>
      <button type="button" className="btn btn-ghost" aria-label="Close dialog" disabled={busy} onClick={onClose}>
        <X size={20} aria-hidden="true" />
      </button>
    </header>
    {children}
  </dialog>;
}

function CreatePortfolioDialog({ market, onCancel }: { market: Market; onCancel: () => void }) {
  const navigate = useNavigate();
  const mounted = useMounted();
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (saving) return;
    const form = new FormData(event.currentTarget);
    const settings = readSettings(form);
    const capital = readAmount(form, 'capital');
    const strategy = String(form.get('strategy') ?? '');
    if (!settings || capital === undefined || capital <= 0 || !isPortfolioStrategy(strategy)) {
      setError('Enter a name, model alias, a 5%–20% allocation cap, strategy and positive starting capital.');
      return;
    }

    setSaving(true);
    setError('');
    try {
      const created = await createPortfolio({ ...settings, market, capital, strategy });
      if (mounted.current) navigate(portfolioLink(market, created.id), { state: { notice: 'Claw portfolio created.' } });
    } catch (error) {
      setError(messageOf(error));
    } finally {
      setSaving(false);
    }
  }

  return <PortfolioDialog title="Create Claw portfolio" onClose={onCancel} busy={saving}>
    <p className="portfolio-muted">A watchlist does not open positions. All trades are simulated; no brokerage account is created.</p>
    <form onSubmit={submit}>
      <fieldset className="portfolio-fields" disabled={saving}>
        <PortfolioFields focusName />
        <label className="portfolio-field">
          <span className="form-label">Strategy</span>
          <select className="form-input" name="strategy" defaultValue="long_swing" required>
            {Object.entries(portfolioStrategies).map(([code, label]) => <option key={code} value={code}>{label}</option>)}
          </select>
          <small>Long Swing includes a watchlist planner. Other strategies need their own Claw skills.</small>
        </label>
        <label className="portfolio-field">
          <span className="form-label">Starting capital ({market === 'india' ? 'INR' : 'USD'})</span>
          <input className="form-input" name="capital" type="number" step="0.000001" min="0.000001" max={portfolioMoneyLimit} required />
        </label>
      </fieldset>
      {error && <div className="error-box" role="alert">{error}</div>}
      <div className="portfolio-actions">
        <button className="btn btn-primary" type="submit" disabled={saving}>{saving ? 'Creating…' : 'Create portfolio'}</button>
        <button className="btn btn-outline" type="button" disabled={saving} onClick={onCancel}>Cancel</button>
      </div>
    </form>
  </PortfolioDialog>;
}

function PortfolioToolbar({ market, portfolio, list, busy, funding, refresh }: {
  market: Market; portfolio?: PortfolioSummary; list: ReturnType<typeof usePortfolioQuery<PortfolioSummary[]>>; busy?: boolean;
  funding?: { hasOpenPositions: boolean; disabled: boolean; open: () => void };
  refresh?: { loading: boolean; run: () => void };
}) {
  const navigate = useNavigate();
  const [creating, setCreating] = useState(false);
  const entries = (list.data ?? []).filter(item => item.market === market);
  if (portfolio && !entries.some(item => item.id === portfolio.id)) entries.push(portfolio);
  const adjustingCash = funding?.hasOpenPositions === true;
  const capitalAction = adjustingCash ? 'Deposit / Withdraw' : 'Edit initial capital';
  return <section className="portfolio-summary" aria-label="Portfolio overview">
    <header className="portfolio-toolbar">
    <div className="portfolio-toolbar-identity">
      <p className="portfolio-kicker">Claw Portfolios <span> / </span> {market === 'india' ? 'INR' : 'USD'}</p>
      {portfolio ? <>
        <div className="portfolio-switch">
          <h1 className="page-title">{portfolio.name}</h1><ChevronDown size={18} aria-hidden="true" />
          <select aria-label="Switch portfolio" title="Switch portfolio" value={portfolio.id} disabled={busy}
            onChange={event => navigate(portfolioLink(market, event.target.value))}>
            {entries.map(item => <option key={item.id} value={item.id}>{item.name}{item.archived ? ' (archived)' : ''}</option>)}
          </select>
        </div>
        <div className="portfolio-run-meta"><PortfolioStatus portfolio={portfolio} />
          <span>{isPortfolioStrategy(portfolio.strategy) ? portfolioStrategies[portfolio.strategy] : portfolio.strategy} · Simulated, no live orders</span>
          {portfolio.lastRunAt && <span>Last run: {displayTime(portfolio.lastRunAt)}</span>}
        </div>
      </> : <strong>{displayMarket(market)} portfolios</strong>}
    </div>
    <div className="portfolio-toolbar-actions">
      {refresh && <RefreshButton loading={refresh.loading} disabled={busy} refresh={refresh.run} />}
      <button className="btn btn-primary" type="button" aria-haspopup="dialog" disabled={busy} onClick={() => setCreating(true)}>
        <Plus size={17} aria-hidden="true" /> New portfolio
      </button>
    </div>
    {list.error && <div className="portfolio-switch-error" role="status">Portfolio switcher: {list.error}{' '}
      <button className="btn btn-ghost btn-sm" type="button" onClick={list.refresh}>Retry</button>
    </div>}
    {creating && <CreatePortfolioDialog market={market} onCancel={() => setCreating(false)} />}
    </header>
    {portfolio && funding && <PortfolioMetrics portfolio={portfolio} capital={<div>
      <dt>{adjustingCash ? 'Total contributed' : 'Initial capital'}</dt>
      <dd className="portfolio-capital-value">{moneyFormatter(portfolio.currency)(adjustingCash ? portfolio.contributedCapital : portfolio.initialCapital)}
        {!portfolio.archived && <button type="button" className="btn btn-ghost portfolio-capital-icon" aria-label={capitalAction}
          title={capitalAction} aria-haspopup="dialog" disabled={funding.disabled} onClick={funding.open}>
          {adjustingCash ? <ArrowLeftRight size={15} aria-hidden="true" /> : <Pencil size={15} aria-hidden="true" />}
        </button>}
      </dd>
      <dd className="portfolio-metric-note">{adjustingCash ? 'Initial' : 'Net contributions'} {moneyFormatter(portfolio.currency)(
        adjustingCash ? portfolio.initialCapital : portfolio.contributedCapital)}</dd>
    </div>} />}
  </section>;
}

export function PortfoliosPage() {
  const { market } = useParams();
  return isPortfolioMarket(market) ? <MarketPortfolios key={market} market={market} /> : <Navigate to="/" replace />;
}

function MarketPortfolios({ market }: { market: Market }) {
  const query = usePortfolioQuery(fetchPortfolios);
  const portfolios = (query.data ?? []).filter(portfolio => portfolio.market === market);
  const initial = portfolios.find(portfolio => !portfolio.archived) ?? portfolios[0];
  if (initial) return <Navigate to={portfolioLink(market, initial.id)} replace />;

  return <main className="page portfolio-page">
    <Link to={`/${market}`} className="back-link"><ChevronLeft size={16} aria-hidden="true" /> {displayMarket(market)}</Link>
    <PortfolioToolbar market={market} list={query} />
    {!query.data && query.loading && <p className="loading" role="status">Loading portfolios…</p>}
    {query.data && <section className="card portfolio-panel portfolio-empty">
      <Briefcase size={26} aria-hidden="true" />
      <h1>No Claw portfolios yet</h1>
      <p className="portfolio-muted">Choose New portfolio to set up a trading simulation for {displayMarket(market)}.</p>
    </section>}
  </main>;
}

function SettingsForm({ portfolio, disabled, submit }: {
  portfolio: PortfolioSummary;
  disabled: boolean;
  submit: (data: PortfolioSettingsRequest) => void;
}) {
  const [error, setError] = useState('');
  function onSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    const settings = readSettings(form);
    if (!settings) {
      setError('Enter a name, model alias, and a 5%–20% allocation cap.');
      return;
    }
    setError('');
    submit({ ...settings, revision: portfolio.revision });
  }

  return <section className="card portfolio-panel" aria-labelledby="portfolio-settings">
    <h2 id="portfolio-settings">Portfolio details</h2>
    <p className="portfolio-muted">Market and currency cannot be changed after creation.</p>
    <form onSubmit={onSubmit}>
      <fieldset className="portfolio-fields" disabled={disabled}>
        <PortfolioFields portfolio={portfolio} />
      </fieldset>
      {error && <div className="error-box" role="alert">{error}</div>}
      <button className="btn btn-primary" type="submit" disabled={disabled}>Save settings</button>
    </form>
  </section>;
}

function CapitalDialog({ portfolio, hasOpenPositions, busy, error, onClose, submit }: {
  portfolio: PortfolioSummary;
  hasOpenPositions: boolean;
  busy: boolean;
  error: string;
  onClose: () => void;
  submit: (amount: number, requestId: string) => Promise<boolean>;
}) {
  const [target, setTarget] = useState(() => hasOpenPositions ? '' : portfolio.initialCapital.toFixed(6).replace(/0+$/, '').replace(/\.$/, ''));
  const [direction, setDirection] = useState<'deposit' | 'withdrawal'>('deposit');
  const mode = hasOpenPositions ? direction : 'initial';
  const retry = useRef<{ amount: number; requestId: string } | null>(null);
  const preview = capitalEdit(target, portfolio.initialCapital, portfolio.cash, mode);
  const money = moneyFormatter(portfolio.currency);

  async function onSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy) return;
    if ('error' in preview || preview.amount === 0) return;
    if (retry.current?.amount !== preview.amount) retry.current = { amount: preview.amount, requestId: crypto.randomUUID() };
    if (await submit(preview.amount, retry.current.requestId)) onClose();
  }

  return <PortfolioDialog title={hasOpenPositions ? 'Deposit or withdraw cash' : 'Edit initial capital'} onClose={onClose} busy={busy}>
    <p className="portfolio-muted" id="capital-help">
      {hasOpenPositions
        ? 'Initial capital is locked while positions are open. Deposits and withdrawals change available cash and net contributions, not trading P&L.'
        : 'No positions are open. Changing initial capital records the difference in the ledger without rewriting past trades or their P&L.'}
    </p>
    <form onSubmit={onSubmit}>
      {hasOpenPositions && <fieldset className="portfolio-transfer-type" disabled={busy}>
        <legend className="form-label">Adjustment type</legend>
        <label><input type="radio" name="direction" checked={direction === 'deposit'} onChange={() => setDirection('deposit')} /> Deposit</label>
        <label><input type="radio" name="direction" checked={direction === 'withdrawal'} onChange={() => setDirection('withdrawal')} /> Withdraw</label>
      </fieldset>}
      <label className="portfolio-field portfolio-capital-input">
        <span className="form-label">{hasOpenPositions ? 'Amount' : 'New initial capital'} ({portfolio.currency})</span>
        <input className="form-input" name="capital" inputMode="decimal" value={target} disabled={busy} maxLength={20} required data-dialog-focus
          aria-describedby="capital-help capital-preview" onChange={event => setTarget(event.target.value)} />
      </label>
      <div id="capital-preview" className="portfolio-capital-preview" aria-live="polite">
        {'error' in preview ? <p className="portfolio-muted">{target ? preview.error : `Available cash: ${money(portfolio.cash)}`}</p> :
          <dl><div><dt>Ledger adjustment</dt><dd>{preview.amount === 0 ? 'No change' :
            `${mode === 'initial' ? `${preview.amount > 0 ? '+' : '−'}` : preview.amount > 0 ? 'Deposit ' : 'Withdraw '}${money(Math.abs(preview.amount))}`}</dd></div>
          <div><dt>Available cash after change</dt><dd>{money(preview.cashAfter)}</dd></div></dl>}
      </div>
      {error && <div className="error-box" role="alert">{error}</div>}
      <div className="portfolio-actions">
        <button className="btn btn-primary" type="submit" disabled={busy || 'error' in preview || preview.amount === 0}>
          {busy ? 'Saving…' : mode === 'initial' ? 'Save initial capital' : mode === 'deposit' ? 'Deposit cash' : 'Withdraw cash'}
        </button>
        <button className="btn btn-outline" type="button" disabled={busy} onClick={onClose}>Cancel</button>
      </div>
    </form>
  </PortfolioDialog>;
}

function PaperCloseDialog({ position, currency, busy, error, submit, onClose }: {
  position: PortfolioPosition; currency: string; busy: boolean; error: string;
  submit: (observation: PaperCloseObservation) => Promise<boolean>; onClose: () => void;
}) {
  const attempt = useRef<PaperCloseObservation | null>(null);
  const [validation, setValidation] = useState('');
  const minPrice = position.instrumentType === 'option' ? 0 : 0.000001;
  async function onSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy) return;
    const form = new FormData(event.currentTarget);
    const price = Number(form.get('price'));
    const timestamp = new Date(String(form.get('observedAt')));
    if (!Number.isFinite(price) || price < minPrice || !Number.isFinite(timestamp.getTime())) {
      setValidation('Enter a valid fill price and its observation time.');
      return;
    }
    setValidation('');
    const observedAt = timestamp.toISOString();
    if (!attempt.current || attempt.current.price !== price || attempt.current.observedAt !== observedAt) {
      attempt.current = { price, observedAt, requestId: crypto.randomUUID(), source: 'simulated' };
    }
    if (await submit(attempt.current)) onClose();
  }
  return <PortfolioDialog title={`Close ${position.ticker}`} busy={busy} onClose={onClose}>
    <p className="portfolio-muted">Record a simulated fill for the entire position at an observed price. This does not send an order to a broker.</p>
    <form onSubmit={onSubmit}>
      <fieldset className="portfolio-fields" disabled={busy}>
        <label className="portfolio-field"><span className="form-label">Fill price ({currency})</span>
          <input className="form-input" type="number" step="0.000001" min={minPrice} max="1000000000" name="price" required data-dialog-focus /></label>
        <label className="portfolio-field"><span className="form-label">Price observed at (your local time)</span>
          <input className="form-input" type="datetime-local" step="1" name="observedAt" required /></label>
      </fieldset>
      {(validation || error) && <div className="error-box" role="alert">{validation || error}</div>}
      <div className="portfolio-actions">
        <button type="submit" className="btn btn-primary" disabled={busy}>{busy ? 'Recording…' : 'Record simulated close'}</button>
        <button type="button" className="btn btn-outline" disabled={busy} onClick={onClose}>Cancel</button>
      </div>
    </form>
  </PortfolioDialog>;
}

const tabs = [
  { id: 'positions', label: 'Positions', icon: Briefcase },
  { id: 'watchlist', label: 'Watchlist', icon: ListChecks },
  { id: 'activity', label: 'Activity', icon: Activity },
  { id: 'settings', label: 'Settings', icon: Settings2 },
] as const;
type PortfolioTab = typeof tabs[number]['id'];
type Confirmation = {
  title: string; detail: string; label: string; danger?: boolean;
  write: () => Promise<void>; success: string; refreshList?: boolean;
};

function PortfolioTabs({ active, select, counts, children }: {
  active: PortfolioTab; select: (tab: PortfolioTab) => void;
  counts: Partial<Record<PortfolioTab, number>>; children: ReactNode;
}) {
  const refs = useRef<Partial<Record<PortfolioTab, HTMLButtonElement | null>>>({});
  function onKey(event: KeyboardEvent<HTMLButtonElement>, current: number) {
    const last = tabs.length - 1;
    const next = event.key === 'ArrowRight' ? (current + 1) % tabs.length
      : event.key === 'ArrowLeft' ? (current + last) % tabs.length
      : event.key === 'Home' ? 0 : event.key === 'End' ? last : null;
    if (next === null) return;
    event.preventDefault();
    const tab = tabs[next].id;
    select(tab);
    refs.current[tab]?.focus();
  }
  return <>
    <div className="portfolio-tabbar" role="tablist" aria-label="Portfolio views">
      {tabs.map(({ id, label, icon: Icon }, index) => <button key={id} type="button" role="tab"
        id={`portfolio-tab-${id}`} aria-selected={active === id} aria-controls={`portfolio-view-${id}`}
        tabIndex={active === id ? 0 : -1} ref={element => { refs.current[id] = element; }}
        onKeyDown={event => onKey(event, index)} onClick={() => select(id)}>
        <Icon size={16} aria-hidden="true" /> {label}
        {counts[id] !== undefined && <span className="portfolio-tab-count" aria-hidden="true">{counts[id]}</span>}
      </button>)}
    </div>
    {tabs.map(({ id }) => <section key={id} role="tabpanel" hidden={active !== id} tabIndex={active === id ? 0 : -1}
      id={`portfolio-view-${id}`} aria-labelledby={`portfolio-tab-${id}`} className="portfolio-tab-content">
      {active === id && children}
    </section>)}
  </>;
}

function PortfolioDetails({ id, market }: { id: string; market?: Market }) {
  const read = useCallback((signal: AbortSignal) => fetchPortfolio(id, signal), [id]);
  const query = usePortfolioQuery(read);
  const list = usePortfolioQuery(fetchPortfolios);
  const location = useLocation();
  const [search, setSearch] = useSearchParams();
  const tab = tabs.find(item => item.id === search.get('tab'))?.id ?? 'positions';
  const [editingCapital, setEditingCapital] = useState(false);
  const [closingPaper, setClosingPaper] = useState<PortfolioPosition | null>(null);
  const [confirmation, setConfirmation] = useState<Confirmation | null>(null);
  const mounted = useMounted();
  const [pending, setPending] = useState(false);
  const working = useRef(false);
  const closeRequests = useRef(new Map<PortfolioId, string>());
  const [settingsConflict, setSettingsConflict] = useState(false);
  const [calendarVersion, setCalendarVersion] = useState(0);
  const [error, setError] = useState('');
  const [notice, setNotice] = useState<string>(() => location.state?.notice ?? '');

  async function mutate(
    write: () => Promise<void>, success: string, options?: { settings?: boolean },
  ): Promise<boolean> {
    if (working.current || query.loading || query.error || query.data?.portfolio.archived) return false;
    working.current = true;
    setPending(true);
    setError('');
    setNotice('');
    try {
      await write();
      if (mounted.current) {
        setNotice(success);
        query.refresh();
        if (options?.settings) list.refresh();
      }
      return true;
    } catch (error) {
      const conflict = options?.settings && error instanceof PortfolioApiError && [409, 412].includes(error.status);
      if (conflict) setSettingsConflict(true);
      setError(conflict ? `${messageOf(error)} Refresh to load the latest settings before trying again.` : messageOf(error));
      return false;
    } finally {
      working.current = false;
      setPending(false);
    }
  }

  const refresh = () => {
    setError('');
    setSettingsConflict(false);
    query.refresh();
  };
  const detail = query.data;
  const portfolio = detail?.portfolio;
  const disabled = pending || query.loading || !!query.error;
  const openCount = detail?.positions.filter(position => isOpenPosition(position.status)).length ?? 0;
  const hasOpenPositions = openCount > 0;
  const actualMarket = portfolio?.market;
  if (actualMarket !== undefined && !isPortfolioMarket(actualMarket)) {
    return <main className="page portfolio-page">
      <Link to={market ? portfolioLink(market) : '/'} className="back-link"><ChevronLeft size={16} aria-hidden="true" /> Back</Link>
      <div className="error-box" role="alert">This portfolio has an unsupported market.</div>
    </main>;
  }
  if (actualMarket && actualMarket !== market) {
    return <Navigate to={`${portfolioLink(actualMarket, id)}${location.search}`} state={location.state} replace />;
  }

  return <main className="page portfolio-page">
    <Link to={market ? `/${market}` : '/'} className="back-link">
      <ChevronLeft size={16} aria-hidden="true" /> {market ? displayMarket(market) : 'Markets'}
    </Link>
    {market && <PortfolioToolbar market={market} portfolio={portfolio} list={list} busy={pending}
      refresh={{ loading: query.loading, run: refresh }}
      funding={{ hasOpenPositions, disabled, open: () => { setError(''); setEditingCapital(true); } }} />}
    {query.error && <div className="error-box" role="alert">
      {query.error} {detail && 'Showing the last loaded data. Refresh before making changes.'}
    </div>}
    {error && !editingCapital && !closingPaper && !confirmation && <div className="error-box" role="alert">{error}</div>}
    {notice && <p className="portfolio-notice" role="status">{notice}</p>}
    {pending && <p className="portfolio-muted" role="status">Saving portfolio change…</p>}
    {!detail && query.loading && <p className="loading" role="status">Loading portfolio…</p>}
    {detail && portfolio && <>
      <PortfolioTabs active={tab} counts={{ positions: openCount, watchlist: detail.watchlist.filter(item => isActiveWatchItem(item.status)).length }}
        select={selected => setSearch(previous => {
          const next = new URLSearchParams(previous);
          if (selected === 'positions') next.delete('tab'); else next.set('tab', selected);
          return next;
        }, { replace: true, preventScrollReset: true })}>
      {tab === 'watchlist' && detail.watchlistPlan && <p className="portfolio-muted">
        Published watchlist for {detail.watchlistPlan.targetSession} · {displayTime(detail.watchlistPlan.publishedAt)}
      </p>}
      {tab === 'watchlist' && <p className="portfolio-muted">
        Unpublished previews do not appear in the active watchlist. Approved additions add new setups and retain still-valid waiting setups.
      </p>}
      {tab !== 'settings' && <PortfolioHistory view={tab}
        detail={detail}
        disabled={disabled}
        onRemoveWatchItem={item => { setError(''); setConfirmation({
          title: `Remove ${item.ticker} from the watchlist?`, detail: 'This removes the setup from the current watchlist. Existing positions are not affected.',
          label: 'Remove from watchlist', write: () => removePortfolioWatchItem(id, item.id), success: 'Watchlist item removed.',
        }); }}
        onClosePosition={position => { setError(''); if (position.origin === 'agent') { setClosingPaper(position); return; } setConfirmation({
          title: `Request a close for ${position.ticker}?`,
          detail: 'The request stays pending until the runner can record a fresh price. It will not place a live order.',
          label: 'Request close', write: async () => {
            const requestId = closeRequests.current.get(position.id) ?? crypto.randomUUID();
            closeRequests.current.set(position.id, requestId);
            await closePortfolioPosition(id, position.id, requestId);
            closeRequests.current.delete(position.id);
          }, success: 'Close requested. Check Close requests for its status.',
        }); }}
        onVoidPosition={position => { setError(''); setConfirmation({
          title: `Void the ${position.ticker} position?`,
          detail: 'This reverses the simulated entry and cancels any pending close. It does not record a sale.',
          label: 'Void position', danger: true, write: () => voidPortfolioPosition(id, position.id), success: 'Position voided.',
        }); }}
        onCancelCommand={command => { setError(''); setConfirmation({
          title: 'Cancel the pending close request?', detail: 'The position will remain open.',
          label: 'Cancel close request', write: () => cancelPortfolioCommand(id, command.id), success: 'Close request cancelled.',
        }); }}
      />}
      {tab === 'settings' && <div className="portfolio-settings-layout">
        <header className="portfolio-settings-intro">
          <div>
            <p className="portfolio-kicker">Claw portfolio</p>
            <h2>Settings</h2>
            <p className="portfolio-muted">Manage this simulation’s details, operations, and notifications. Some setup, including market calendars and the Telegram bot, is shared.</p>
          </div>
          {portfolio.archived && <span className="portfolio-settings-readonly">Read-only</span>}
        </header>
        {!portfolio.archived && <PortfolioSettingsNavigation showSwingSections={portfolio.strategy === 'long_swing'} />}
        {portfolio.archived ? <section className="card portfolio-panel portfolio-settings-archived">
          <h2>Archived portfolio</h2>
          <p className="portfolio-muted">This portfolio is read-only. Its history remains available in the other tabs.</p>
          <h3>Watchlist preferences</h3>
          <p className="portfolio-instructions">{portfolio.instructions || 'No watchlist preferences saved.'}</p>
        </section> : <>
          <div id="portfolio-basics-settings" className="portfolio-settings-anchor">
            <SettingsForm key={JSON.stringify([portfolio.name, portfolio.instructions, portfolio.modelAlias, portfolio.maxPositionAllocationPct])}
              portfolio={portfolio} disabled={disabled || settingsConflict}
              submit={data => { void mutate(() => savePortfolioSettings(id, data), 'Settings saved.', { settings: true }); }} />
          </div>
          {portfolio.strategy === 'long_swing' && <div id="portfolio-calendar-settings" className="portfolio-settings-anchor">
            <PortfolioCalendarSettings key={id} id={id} market={portfolio.market}
              disabled={disabled} onExtended={() => setCalendarVersion(value => value + 1)} />
          </div>}
          {portfolio.strategy === 'long_swing' && <div id="portfolio-schedule-settings" className="portfolio-settings-anchor">
            <PortfolioScheduleSettings key={`${id}:${calendarVersion}`} id={id} market={portfolio.market} disabled={disabled} />
          </div>}
          <div id="portfolio-telegram-settings" className="portfolio-settings-anchor">
            <PortfolioTelegramSettings key={id} id={id} market={portfolio.market} disabled={disabled} />
          </div>
          <div id="portfolio-archive-settings" className="portfolio-settings-anchor portfolio-settings-archive">
            <section className="card portfolio-panel portfolio-archive" aria-labelledby="portfolio-archive">
              <div>
                <h2 id="portfolio-archive">Archive portfolio</h2>
                <p className="portfolio-muted">{hasOpenPositions
                  ? 'Close or void open positions before archiving.' : 'Archive this simulation and make it read-only.'}</p>
              </div>
              <button type="button" className="btn btn-danger" disabled={disabled || hasOpenPositions} onClick={() => {
                setError('');
                setConfirmation({ title: `Archive ${portfolio.name}?`, detail: 'Its history will remain accessible, but the portfolio will no longer be editable.',
                  label: 'Archive portfolio', danger: true, write: () => archivePortfolio(id), success: 'Claw portfolio archived.', refreshList: true });
              }}>Archive portfolio</button>
            </section>
          </div>
        </>}
      </div>}
      </PortfolioTabs>
      {closingPaper && !portfolio.archived && <PaperCloseDialog position={closingPaper} currency={portfolio.currency}
        busy={disabled} error={error} onClose={() => { setClosingPaper(null); setError(''); }}
        submit={observation => mutate(() => recordPortfolioClose(id, closingPaper.id, observation), 'Simulated close recorded.')} />}
      {editingCapital && !portfolio.archived && <CapitalDialog portfolio={portfolio} hasOpenPositions={hasOpenPositions} busy={pending || query.loading}
        error={error} onClose={() => { setEditingCapital(false); setError(''); }}
        submit={(amount, requestId) => mutate(() => adjustPortfolioCapital(id, {
          amount, requestId, note: '', expectedRevision: portfolio.revision, adjustInitial: !hasOpenPositions,
        }), !hasOpenPositions ? 'Initial capital updated.' : amount > 0 ? 'Cash deposited.' : 'Cash withdrawn.')} />}
      {confirmation && <PortfolioDialog title={confirmation.title} busy={pending} onClose={() => { setConfirmation(null); setError(''); }}>
        <p className="portfolio-muted">{confirmation.detail}</p>
        {error && <div className="error-box" role="alert">{error}</div>}
        <div className="portfolio-actions">
          <button type="button" className={confirmation.danger ? 'btn btn-danger' : 'btn btn-primary'} disabled={disabled}
            onClick={async () => {
              if (await mutate(confirmation.write, confirmation.success, { settings: confirmation.refreshList })) setConfirmation(null);
            }}>{pending ? 'Saving…' : confirmation.label}</button>
          <button type="button" className="btn btn-outline" data-dialog-focus disabled={pending}
            onClick={() => { setConfirmation(null); setError(''); }}>Back</button>
        </div>
      </PortfolioDialog>}
    </>}
  </main>;
}

export function PortfolioDetailPage() {
  const { market, portfolioId } = useParams();
  if (!portfolioId || (market !== undefined && !isPortfolioMarket(market))) return <Navigate to="/" replace />;
  return <PortfolioDetails key={`${market ?? 'legacy'}/${portfolioId}`} id={portfolioId} market={market} />;
}
