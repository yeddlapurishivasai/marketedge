import { authFetch } from './api';
import type { Market } from './api';

export type PortfolioId = string | number;

export interface PortfolioSummary {
  canSelectData: boolean;
  id: PortfolioId;
  name: string;
  market: string;
  currency: string;
  strategy: string;
  archived: boolean;
  revision: number;
  instructions: string;
  cash: number;
  contributedCapital: number;
  initialCapital: number;
  equity: number | null;
  realizedPnl: number;
  totalOpenRiskAmount: number;
  agentReservedCapital: number;
  hasUnboundedOpenRisk: boolean;
  maxPositionAllocationPct: number;
  lastRunAt: string | null;
}

export interface PortfolioPosition {
  id: PortfolioId;
  ticker: string;
  origin: 'swing' | 'agent';
  instrumentType: 'stock' | 'option' | 'future';
  direction: 'long' | 'short';
  contractMultiplier: number;
  quantity: number;
  entry: number;
  entryCost: number;
  unrealizedPnl: number | null;
  initialStop: number;
  currentStop: number;
  initialRiskAmount: number | null;
  openRiskAmount: number | null;
  status: string;
  lastPrice: number | null;
  markAt: string | null;
  source: string;
  realizedPnl: number | null;
}

export interface PortfolioWatchItem {
  id: PortfolioId;
  ticker: string;
  rank: number;
  confidence: number;
  reason: string;
  targetSession: string | null;
  firstSession: string | null;
  lastSession: string | null;
  status: string;
  trigger: number;
  maxEntry: number;
  stop: number;
  maxQuantity: number;
  entryThesis?: SwingEntryThesis | null;
  replacement?: { positionId: string; reason: string } | null;
  reviewState?: 'unreviewed' | 'keep' | 'wait_for_retest' | 'suspend' | 'retire' | 'review_unavailable';
  reviewPriority?: number | null;
  reviewedForSession?: string | null;
  reviewedAt?: string | null;
  reviewReason?: string | null;
}

export interface SwingEntryThesis {
  setup: string;
  confirmation: string;
  invalidation: string;
  priorityRationale: string;
}

export interface PortfolioCommand {
  id: PortfolioId;
  positionId: PortfolioId;
  status: string;
  at: string;
}

export interface PortfolioDetail {
  portfolio: PortfolioSummary;
  watchlistPlan: { targetSession: string | null; publishedAt: string } | null;
  positions: PortfolioPosition[];
  positionTheses?: Record<string, { entryThesis: SwingEntryThesis; replacement?: PortfolioWatchItem['replacement'] }>;
  watchlist: PortfolioWatchItem[];
  commands: PortfolioCommand[];
}

type SettingsFields = Pick<PortfolioSummary, 'name' | 'instructions'>;

export type PortfolioSettingsRequest = SettingsFields & Pick<PortfolioSummary, 'revision'> & {
  maxPositionAllocationPct?: number;
};
export interface PortfolioCapitalRequest {
  amount: number;
  requestId: string;
  note: string;
  expectedRevision?: number;
  adjustInitial?: boolean;
}

export class PortfolioApiError extends Error {
  readonly status: number;

  constructor(status: number, message: string) {
    super(message);
    this.name = 'PortfolioApiError';
    this.status = status;
  }
}

const BASE = '/api/portfolios';
const segment = (id: PortfolioId) => encodeURIComponent(id);
const portfolioPath = (id: PortfolioId) => `${BASE}/${segment(id)}`;

async function request(path: string, init?: RequestInit): Promise<Response> {
  const response = await authFetch(path, init);
  if (response.ok) return response;

  let message: string | undefined;
  const type = response.headers.get('content-type') ?? '';
  if (type.includes('json')) {
    try {
      const problem = await response.json();
      const errors = problem?.errors && Object.values(problem.errors).flat();
      const validation = Array.isArray(errors) && errors.filter(value => typeof value === 'string').join(' ');
      message = [problem?.detail, problem?.message, validation, problem?.title, problem]
        .find(value => typeof value === 'string' && value.trim());
    } catch { /* Fall back to the HTTP status when the error body is invalid. */ }
  } else if (!type.includes('html')) {
    message = (await response.text()).trim();
  }

  const fallback = response.status === 401 ? 'Sign in to access paper portfolios.'
    : response.status === 403 ? 'You do not have permission for this portfolio request.'
    : response.status === 404 ? 'Portfolio or item not found.'
    : `Portfolio request failed (${response.status}).`;
  throw new PortfolioApiError(response.status, message || fallback);
}

function jsonBody(method: 'POST' | 'PUT', data: unknown): RequestInit {
  return { method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(data) };
}

export interface ExecutionSelection { accountId: string; lots: number; version: string }
export interface ExecutionView {
  sessionDate: string;
  selection: ExecutionSelection | null;
  approval: { version: string; expiresAt: string; revokedAt: string | null } | null;
  blocker: string | null;
  maxLots: number;
  stopPercent: number;
  targetPercent: number | null;
  limitOffset: number;
  history: {
    broker: string; accountId: string; symbol: string; signalAt: string; state: string; active: boolean; units: number;
    orders: { leg: string; filled: number; status: string; averagePrice: number | null; cancelRequestedAt: string | null }[];
    stop: { status: string; units: number; stopTrigger: number; stopLimit: number; targetTrigger: number | null } | null;
  }[];
}

export async function fetchExecution(id: string, signal: AbortSignal): Promise<ExecutionView> {
  return (await request(`${portfolioPath(id)}/execution`, { signal, cache: 'no-store' })).json();
}

export const selectExecution = (id: string, accountId: string, lots: number, version?: string) =>
  request(`${portfolioPath(id)}/execution`, jsonBody('PUT', { accountId, lots, version }));

export const setLive = (id: string, action: 'start' | 'stop', version: string, targetPercent?: number) =>
  request(`${portfolioPath(id)}/execution/${action}`, jsonBody('POST', { version, targetPercent }));

export async function fetchPortfolios(signal?: AbortSignal): Promise<PortfolioSummary[]> {
  return (await request(BASE, { signal })).json();
}

export interface AutomationSettings {
  version: number;
  accountId: string | null;
  modelId: string | null;
  budgetUsd: number;
  autoStart: boolean;
  nightlyEnabled: boolean;
  nightlyTime: string;
  destinationIds: string[];
}
export interface AutomationOutcome {
  id: string;
  at: string;
  status: 'queued' | 'running' | 'completed' | 'stopped' | 'failed';
  detail: string | null;
  session: string;
  budgetReserved: boolean;
  attempt: number;
}
export interface MonitorRow {
  id: string;
  name: string;
  strategy: string;
  revision: number;
  positions: number;
  watchlist: number;
  version: number;
  autoStart: boolean;
  canStart: boolean;
  startedAt: string | null;
  stoppedToday: boolean;
  nextCheck: string | null;
  daily: AutomationOutcome | null;
  model: string | null;
  nightlyEnabled: boolean;
  nightlyTime: string | null;
  review: AutomationOutcome | null;
  reviewStage: string | null;
  reviewStopped: boolean;
  scalpingStatus?: string | null;
  todayPoints?: number | null;
}
export interface PortfolioMonitor {
  readOnly: boolean;
  asOf: string;
  workerOnline: boolean;
  marketOpen: boolean;
  portfolios: MonitorRow[];
}

export async function fetchPortfolioMonitor(market: Market, signal: AbortSignal): Promise<PortfolioMonitor> {
  return (await request(`${BASE}/monitor?market=${encodeURIComponent(market)}`, { signal, cache: 'no-store' })).json();
}

export interface ScalpSettings {
  version: number;
  accountId: string | null;
  lots: number;
  modelId: string;
  modelVersion: number;
  budgetUsd: number;
  autoStart: boolean;
  destinationIds: string[];
}

export interface ScalpDashboard {
  settings: ScalpSettings | null;
  running: boolean;
  stopRequestedAt: string | null;
  online: boolean;
  blocker: string | null;
  defaultAccount: string | null;
  today: ScalpRunView | null;
  history: ScalpRunSummary[];
}

export interface ScalpRunSummary {
  id: string;
  date: string;
  createdAt: string;
  status: 'queued' | 'running' | 'completed' | 'failed' | 'paused' | 'attention' | 'locked' | 'stopping' | 'stopped' | 'restarting';
  restartBlocker?: string | null;
  model: string;
  source: string;
  error: string | null;
  minutes: number;
  points: number;
  gross: number | null;
  net: number | null;
  entries: number;
  priced: number;
  unsettled: number;
  spentUsd: number;
  sendTelegram: boolean;
  sent: number;
  pending: number;
  failed: number;
}

export interface MinuteBar {
  start: string;
  open: number;
  high: number;
  low: number;
  close: number;
}

export interface ScalpEvent {
  at: string;
  observedAt?: string | null;
  decision?: 'approved' | 'rejected' | 'expired' | 'blocked' | 'failed' | null;
  reused?: boolean | null;
  notReviewed?: string | null;
  premium?: {
    symbol: string;
    expiry: string;
    strike: number;
    right: 'CE' | 'PE';
    units: number;
    entry: number;
    exit: number | null;
    basis: 'depth' | '1m open' | '1m close';
  } | null;
  kind: string;
  detail: string;
  side?: string | null;
  price?: number | null;
  stop?: number | null;
  target?: number | null;
  points?: number | null;
  gross?: number | null;
  net?: number | null;
  message?: string | null;
  cash?: number | null;
}

export interface ScalpRunView {
  run: ScalpRunSummary;
  scanCount?: number | null;
  reconstructed?: boolean;
  bars: MinuteBar[];
  events: ScalpEvent[];
  cash: number | null;
  lossLimit: number;
  profitLimit: number;
  deliveries: { topic: string; thread: number; sent: number; pending: number; failed: number }[];
}

export interface SimulationRequest {
  requestId: string;
  date: string;
  version: number;
  modelId: string;
  modelVersion: number;
  budgetUsd: number | null;
  sendTelegram: boolean;
  topics?: { id: string; version: number; botVersion: number }[];
}

export async function fetchScalping(id: PortfolioId, signal: AbortSignal): Promise<ScalpDashboard> {
  return (await request(`${portfolioPath(id)}/scalping`, { signal, cache: 'no-store' })).json();
}

export async function saveScalping(id: PortfolioId, settings: ScalpSettings): Promise<ScalpDashboard> {
  return (await request(`${portfolioPath(id)}/scalping`, jsonBody('PUT', settings))).json();
}

export type ScalpControl = 'start' | 'pause' | 'stop' | 'restart';

export async function setScalping(id: PortfolioId, action: ScalpControl, version: number): Promise<ScalpDashboard> {
  return (await request(`${portfolioPath(id)}/scalping/${action}`, jsonBody('POST', { version }))).json();
}

export async function fetchSimulations(id: PortfolioId, signal: AbortSignal): Promise<ScalpRunSummary[]> {
  return (await request(`${portfolioPath(id)}/simulations`, { signal, cache: 'no-store' })).json();
}

export async function startSimulation(id: PortfolioId, data: SimulationRequest): Promise<{ id: string }> {
  const { topics, ...requestData } = data;
  const payload = data.sendTelegram ? { ...requestData, topics } : requestData;
  return (await request(`${portfolioPath(id)}/simulations`, jsonBody('POST', payload))).json();
}

export async function fetchScalpRun(id: PortfolioId, runId: string, simulation: boolean, signal: AbortSignal): Promise<ScalpRunView> {
  const path = simulation ? 'simulations' : 'scalping/runs';
  return (await request(`${portfolioPath(id)}/${path}/${segment(runId)}`, { signal, cache: 'no-store' })).json();
}

export async function stopWatchlist(id: PortfolioId, jobId: string): Promise<void> {
  await request(`${portfolioPath(id)}/watchlist/${segment(jobId)}/stop`, { method: 'POST' });
}

export interface ReviewWindow {
  targetSession: string;
  asOfSession: string;
  publishedAt: string | null;
  telegram: { total: number; sent: number; pending: number; lastSentAt: string | null } | null;
}
export interface ReviewReceipt {
  id: string;
  status: AutomationOutcome['status'] | 'already_reviewed';
  at: string;
  attempt: number;
}
export interface NightlyRun {
  job: AutomationOutcome;
  model: string | null;
  stage: string | null;
  telegram: ReviewWindow['telegram'];
}
export interface NightlyRunPage { runs: NightlyRun[]; nextBefore: string | null }

export async function fetchNightlyRuns(id: PortfolioId, before: string | undefined, signal: AbortSignal): Promise<NightlyRunPage> {
  const cursor = before ? `?before=${encodeURIComponent(before)}` : '';
  return (await request(`${portfolioPath(id)}/watchlist/runs${cursor}`, { signal, cache: 'no-store' })).json();
}

export interface AutomationView {
  settings: AutomationSettings;
  marketOpen: boolean;
  running: boolean;
  stoppedToday: boolean;
  nextCheck: string | null;
  nextReview: string | null;
  reviewAvailableAt: string | null;
  reviewWindow: ReviewWindow | null;
  canReview: boolean;
  workerOnline: boolean;
  blockers: string[];
  daily: AutomationOutcome | null;
  review: AutomationOutcome | null;
}

export async function getAutomation(id: PortfolioId, signal: AbortSignal): Promise<AutomationView> {
  return (await request(`${portfolioPath(id)}/schedule`, { signal, cache: 'no-store' })).json();
}

export async function saveAutomation(id: PortfolioId, settings: AutomationSettings): Promise<AutomationView> {
  return (await request(`${portfolioPath(id)}/schedule`, jsonBody('PUT', settings))).json();
}

export async function setDaily(id: PortfolioId, start: boolean, version: number): Promise<AutomationView> {
  return (await request(`${portfolioPath(id)}/daily/${start ? 'start' : 'stop'}`, jsonBody('POST', { version }))).json();
}

export async function requestWatchlist(id: PortfolioId, version: number, options: {
  settings?: AutomationSettings; targetSession?: string; forceAttempt?: number;
} = {}): Promise<ReviewReceipt> {
  return (await request(`${portfolioPath(id)}/watchlist/run`, jsonBody('POST', { version, ...options }))).json();
}

export async function fetchPortfolio(id: PortfolioId, signal?: AbortSignal): Promise<PortfolioDetail> {
  return (await request(portfolioPath(id), { signal })).json();
}

export async function savePortfolioSettings(id: PortfolioId, data: PortfolioSettingsRequest): Promise<void> {
  await request(`${portfolioPath(id)}/settings`, jsonBody('PUT', data));
}

export async function adjustPortfolioCapital(id: PortfolioId, data: PortfolioCapitalRequest): Promise<void> {
  await request(`${portfolioPath(id)}/capital`, jsonBody('POST', data));
}

export async function removePortfolioWatchItem(id: PortfolioId, itemId: PortfolioId): Promise<void> {
  await request(`${portfolioPath(id)}/watchlist/${segment(itemId)}`, { method: 'DELETE' });
}

export async function voidPortfolioPosition(id: PortfolioId, positionId: PortfolioId): Promise<void> {
  await request(`${portfolioPath(id)}/positions/${segment(positionId)}`, { method: 'DELETE' });
}

export async function closePortfolioPosition(id: PortfolioId, positionId: PortfolioId, requestId: string): Promise<void> {
  await request(`${portfolioPath(id)}/positions/${segment(positionId)}/close`, jsonBody('POST', { requestId }));
}

export interface PaperCloseObservation {
  requestId: string;
  price: number;
  observedAt: string;
  source: 'simulated';
}

export async function recordPortfolioClose(id: PortfolioId, positionId: PortfolioId, observation: PaperCloseObservation): Promise<void> {
  await request(`${portfolioPath(id)}/positions/${segment(positionId)}/close-simulated`, jsonBody('POST', observation));
}

export async function cancelPortfolioCommand(id: PortfolioId, commandId: PortfolioId): Promise<void> {
  await request(`${portfolioPath(id)}/commands/${segment(commandId)}`, { method: 'DELETE' });
}

export async function archivePortfolio(id: PortfolioId): Promise<void> {
  await request(portfolioPath(id), { method: 'DELETE' });
}
