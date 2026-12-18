import { authFetch } from './api';

export type IndexCode = 'NIFTY50' | 'SENSEX';
export type ForecastMode = 'daily' | 'weekly' | 'monthly' | 'expiry-intraday';
export type RiskTier = 'low' | 'medium' | 'high';
export type StrategySide = 'selling' | 'buying';
export interface BrokerConnection {
  status: string;
  configured: boolean;
  brokerUserId?: string | null;
  loginAt?: string | null;
  expiresAt?: string | null;
  lastError?: string | null;
}
export interface OiPeak {
  strike: number;
  openInterest: number;
}
export interface OptionExpiryLevels {
  expiry: string;
  nearest: boolean;
  monthly: boolean;
  support: number | null;
  resistance: number | null;
  highestCallOi: OiPeak | null;
  highestPutOi: OiPeak | null;
}
export interface ChartLevels {
  timeframe: '5m' | '1D' | '1W';
  support: number | null;
  resistance: number | null;
  lastBarAt: string | null;
  barCount: number;
}
export interface MarketInputQuote {
  instrument: string;
  expiry: string | null;
  observedAt: string;
  lastPrice: number;
  previousClose: number | null;
  changePct: number | null;
  open: number | null;
  high: number | null;
  low: number | null;
  delayed: boolean;
}
export interface OptionLevelSummary {
  spot: number;
  spotObservedAt: string;
  basis: 'live' | 'last-session';
  fromDailyClose?: boolean;
  indiaVix: MarketInputQuote | null;
  crudeOil: MarketInputQuote | null;
  charts: ChartLevels[];
  warnings: string[];
  expiries: OptionExpiryLevels[];
}
export type SlotId = 'W1' | 'W2' | 'M1' | 'M2' | 'M3';
export interface AnalysisSlot {
  id: SlotId;
  fundamentalPct: number;
  expiry: string | null;
  targetAt: string | null;
  sessions: number | null;
  overlap: string | null;
  unavailableReason: string | null;
}
export interface OptionGreeks {
  delta: number;
  gamma: number;
  theta: number;
  vega: number;
  rho: number;
}
export interface OptionMetric {
  premium: number;
  ivPct: number | null;
  greeks: OptionGreeks | null;
}
export interface ExpiryMetrics {
  expiry: string;
  atmStrike: number | null;
  call: OptionMetric | null;
  put: OptionMetric | null;
  straddle: number | null;
  premiumDifference: number | null;
  forward: number | null;
  atmIvPct: number | null;
  impliedMove: number | null;
  impliedMovePct: number | null;
  skewIvPoints: number | null;
  wingPriceDifference: number | null;
  futureSymbol: string | null;
  futureExpiry: string | null;
  futurePrice: number | null;
  basisPoints: number | null;
  observedAt: string | null;
  priceBasis: string;
  limitation: string | null;
}
export interface AnalysisMarket {
  levels: OptionLevelSummary;
  cutoff: string;
  dayTarget: string | null;
  dayLabel: string;
  slots: AnalysisSlot[];
  derivatives: ExpiryMetrics[];
  statistics: {
    atr14: number | null;
    realisedVolPct: number | null;
    gapPct: number | null;
    openingLow: number | null;
    openingHigh: number | null;
    intradayChangePct: number | null;
    return1Pct?: number | null;
    return5Pct?: number | null;
    return20Pct?: number | null;
    completedBars?: number;
    openingBreak?: 'above' | 'below' | 'inside' | null;
    gapFilled?: boolean | null;
    recentMovePct?: number | null;
    reversal?: boolean | null;
  };
  warnings: string[];
}
export interface OptionChainResult {
  indexCode: IndexCode;
  status: 'disconnected' | 'completed';
  levels: OptionLevelSummary | null;
  market: AnalysisMarket | null;
}
export interface PriceBand {
  low: number;
  high: number;
}
export interface RangeOutlook {
  role: 'day' | 'expiry' | 'day-expiry';
  label: string;
  targetAt: string;
  travel: PriceBand;
  close: PriceBand;
  direction: 'Bullish' | 'Neutral' | 'Bearish';
  samples: number | null;
}
export interface FuturesExit {
  symbol: string;
  expiry: string;
  lower: number;
  upper: number;
  candleMinutes: number;
  exitBy: string;
}
export interface ManualExitPlan {
  intradayExitBy: string;
  carryExitBy: string | null;
  intraday: FuturesExit | null;
  carry: FuturesExit | null;
  planningOnly: boolean;
  limitation: string | null;
}
export interface SpreadEstimate {
  shortSymbol: string;
  sell: number;
  hedgeSymbol: string;
  buy: number;
  lotSize: number;
  netCredit: number;
  reward: number;
  stressedLoss: number;
  rewardRisk: number;
  maxLoss: number;
  estimatedCosts: number;
  method: string;
}
export interface SpreadSide {
  side: 'PE' | 'CE';
  pair: SpreadEstimate | null;
  reason: string | null;
}
export interface StopSide {
  level: number;
  basis: 'spot' | 'future';
  status: 'confirmed' | 'provisional' | 'planning' | 'breached' | 'stale' | 'expired' | 'missing' | 'conflict';
  code: string;
  reason: string | null;
  spread?: SpreadSide | null;
}
export interface TargetStops {
  role: RangeOutlook['role'];
  symbol: string | null;
  futureExpiry: string | null;
  candleMinutes: number;
  exitBy: string;
  validUntil: string | null;
  put: StopSide;
  call: StopSide;
}
export interface SellingReference {
  legs: { symbol: string; action: string; type: string; strike: number }[];
  lotSize: number;
  grossCredit: number;
  grossMaxLoss: number;
  estimatedCosts: number | null;
  netCredit: number | null;
  netMaxLoss: number | null;
  lowerBreakeven: number;
  upperBreakeven: number;
  intraday: FuturesExit;
  carry: FuturesExit | null;
  planningOnly: boolean;
  instructions: string;
}
export interface ReferenceAnalytics {
  legs: OptionMetric[];
  netGreeks: OptionGreeks;
}
export interface PredictionOutput {
  indexCode: IndexCode;
  slot: SlotId;
  expiry: string | null;
  asOf: string;
  generatedAt: string;
  fundamentalPct: number;
  effectiveFundamentalPct: number;
  outlooks: RangeOutlook[];
  calculatedOutlooks?: RangeOutlook[] | null;
  manualExits?: ManualExitPlan | null;
  stops?: TargetStops[] | null;
  pricingSource?: string | null;
  pricingAsOf?: string | null;
  reference: SellingReference | null;
  referenceLimitation: string | null;
  reasons: string[];
  limitations: string[];
  source: 'ai' | 'calculated';
  model: string;
  rulesVersion: string;
  promptVersion: string;
  inputTokens: number;
  outputTokens: number;
  costUsd: number | null;
}
export interface AnalysisResponse {
  disconnected?: boolean;
  market: AnalysisMarket | null;
  prediction: PredictionOutput | null;
  analytics: ReferenceAnalytics | null;
  error: string | null;
  replayed: boolean;
}
export interface AnalysisReceipt {
  serverDate: number | null;
  wallTime: number;
  monotonicTime: number;
}
export interface FundamentalGrowth {
  value: number | null;
  comparable: number;
  negativeBases: number;
  currentValue?: number | null;
  previousValue?: number | null;
}
export interface IndexPePoint {
  date: string;
  pe: number | null;
  unavailableReason: string | null;
  close: number | null;
  capturedAt: string;
  sourceUrl: string;
}
export interface IndexTechnicals {
  indexCode: IndexCode;
  range: 'all' | '1m' | '3m' | '6m' | '1y';
  from: string;
  to: string;
  latestPe: number | null;
  asOf: string | null;
  capturedAt: string | null;
  sourceUrl: string | null;
  status: string;
  lastCheckedAt: string | null;
  lastError: string | null;
  historyFrom: string | null;
  points: IndexPePoint[];
  warnings: string[];
  latestClose: number | null;
  knownAt: string;
}
export interface IndexFundamentalCompany {
  isin: string;
  symbol: string | null;
  companyName: string;
  status: 'reported' | 'not-reported' | 'unmapped';
  reportedAt: string | null;
  reportingBasis: string | null;
  source: string | null;
  sourceUrl: string | null;
  capturedAt: string | null;
  sales: FundamentalGrowth;
  operatingProfit: FundamentalGrowth;
  pat: FundamentalGrowth;
  eps: FundamentalGrowth;
  growing: boolean | null;
  marketCap: number | null;
  marketCapAsOf: string | null;
}
export interface IndexFundamentals {
  indexCode: IndexCode;
  quarterEnd: string;
  comparisonQuarterEnd: string;
  quarters: string[];
  membershipStatus: string;
  membershipAsOf: string | null;
  membershipCapturedAt: string | null;
  lastAttemptAt: string | null;
  membershipError: string | null;
  membershipSources: string[];
  summary: {
    total: number;
    reported: number;
    reportedPct: number | null;
    growing: number;
    growthUnknown: number;
    growingPct: number | null;
    sales: FundamentalGrowth;
    operatingProfit: FundamentalGrowth;
    pat: FundamentalGrowth;
    eps: FundamentalGrowth;
  };
  companies: IndexFundamentalCompany[];
  warnings: string[];
  refresh?: {
    enabled: boolean;
    hourIst: number;
    status: string;
    completedAt: string | null;
    lastSuccessfulAt: string | null;
  };
}
export interface OptionLeg {
  exchange: string;
  tradingSymbol: string;
  instrumentToken: number;
  direction: 'buy' | 'sell';
  quantity: number;
  strike: number;
  optionType: 'CE' | 'PE';
  entryPrice: number;
  quoteObservedAt?: string | null;
  observedAt?: string | null;
  priceBasis?: 'captured-bid-ask' | 'last-traded-reference' | null;
  impliedVolatility?: number | null;
  greeks?: Record<string, number> | null;
}
export interface ScenarioProfitProbability {
  probability: number | null;
  probabilityType: 'model-implied' | 'unavailable';
  condition: { low: number | null; high: number | null; at: string };
  gridPoints: number;
  matchedGridPoints: number;
  reason: string;
}
export interface OptionCandidate {
  id: string;
  side: StrategySide;
  riskTier: RiskTier;
  riskTierReasons?: string[];
  riskTierRule?: string;
  riskExposureRatio?: number | null;
  strategy: string;
  expiry: string;
  lotSize: number;
  legs: OptionLeg[];
  netPremium: number;
  maxProfit: number | null;
  maxLoss: number | null;
  grossMaxLoss?: number | null;
  grossMaxProfit?: number | null;
  payoffBasis?: 'net-after-configured-charges' | 'gross-before-charges';
  modelMetricsReason?: string | null;
  costEstimate: number | null;
  capitalBasis: number | null;
  rewardRisk: number | null;
  probabilityOfProfit: number | null;
  probabilityType: string;
  probabilityReason?: string | null;
  scenarioProfitProbabilities?: Record<string, ScenarioProfitProbability>;
  scenarioIds: string[];
  moneyness?: 'ITM' | 'ATM' | 'OTM' | null;
  technicalStop?: { lower?: number | null; upper?: number | null; trigger: string } | null;
  estimatedStopLoss?: number | null;
  estimatedStopLossReason?: string | null;
  targetPremium?: number | null;
  targetProfit?: number | null;
  grossTargetProfit?: number | null;
  executionStatus?: string | null;
  requiresLiveRevalidation?: boolean;
  quoteAsOf?: string | null;
  quoteObservedAt?: string | null;
  plannedExitAt?: string | null;
  warnings: string[];
}
export interface ConstituentValuation {
  symbol: string;
  companyName: string;
  weightPct: number;
  weightSource?: string | null;
  weightAsOf?: string | null;
  valuationSource?: string | null;
  valuationAsOf?: string | null;
  analystCount?: number | null;
  earningsGrowthYoyPct?: number | null;
  revenueGrowthYoyPct?: number | null;
  aiModel?: string | null;
  aiPriceForecasts?: { horizon: string; low: number | null; base: number | null; high: number | null }[];
  indexContributions?: { low?: number | null; base?: number | null; high?: number | null };
  livePrice: number | null;
  fairLow: number | null;
  fairBase: number | null;
  fairHigh: number | null;
  lowMovePct: number | null;
  baseMovePct: number | null;
  highMovePct: number | null;
  method: string;
  latestQuarterEnd?: string | null;
  reason?: string | null;
  sector?: string;
  [key: string]: unknown;
}
export interface AnalysisIndicator {
  key: string; label: string; value: number | string | null; unit?: string;
  direction?: string; contribution?: number | null; reason?: string;
  contributionUnit?: string; contextOnly?: boolean; timeframe?: string;
  signalContribution?: number | null;
  influenceRole?: 'directional' | 'context';
  contributionBasis?: string | null;
  asOf?: string | null; observedAt?: string | null; source?: string | null; sourceUrl?: string | null;
  sessionDate?: string | null; min?: number; max?: number;
  [key: string]: unknown;
}
export interface AnalysisDimension {
  key: string;
  label: string;
  score: number | null;
  scale: string;
  coverage: number | null;
  reason?: string | null;
  asOf?: string | null;
  source?: string | null;
  indicators: AnalysisIndicator[];
}
export interface WeightReference {
  sourceType?: string | null;
  sourceDate?: string | null;
  sourceUrl?: string | null;
  method?: string | null;
  rawEquityNavPct?: number | null;
  [key: string]: unknown;
}
export interface ForecastScenario {
  id: string;
  label: string;
  low: number | null;
  high: number | null;
  probability: number | null;
  probabilityType: string;
  intervalType?: string;
  targetAt?: string | null;
  reason?: string;
}
export interface MarketNewsItem {
  title: string;
  url?: string | null;
  publishedAt?: string | null;
  source?: string | null;
  sourceUrl?: string | null;
  timestampBasis?: string;
  untrustedText?: boolean;
  [key: string]: unknown;
}
export interface OptionsMarketContext {
  dimension?: AnalysisDimension | null;
  news?: MarketNewsItem[];
  evidence?: {
    flows?: {
      status: 'available' | 'partial' | 'unavailable';
      source?: string;
      sourceUrl?: string | null;
      documentationUrl?: string | null;
      asOf?: string | null;
      sessionDate?: string | null;
      capturedAt?: string;
      unit?: 'INR crore';
      fii?: { buy: number | null; sell: number | null; net: number | null } | null;
      dii?: { buy: number | null; sell: number | null; net: number | null } | null;
      quoteType?: 'last-reported-end-of-day';
      asOfPrecision?: 'session-date';
      unitBasis?: string;
      reason?: string;
    } | null;
    crude?: {
      name: string;
      price: number | null;
      previousClose?: number | null;
      changePct?: number | null;
      unit?: string;
      currency?: string;
      source?: string;
      sourceUrl?: string | null;
      quoteType?: string;
      asOf?: string | null;
      asOfPrecision?: string;
      sessionDate?: string | null;
      asOfMeaning?: string;
      isAlternative?: boolean;
      comparison?: string;
      [key: string]: unknown;
    } | null;
    capturedAt?: string;
    [key: string]: unknown;
  } | null;
  [key: string]: unknown;
}
export interface FundamentalRange {
  status: string;
  low: number | null;
  base: number | null;
  high: number | null;
  coverage: number | null;
  aiCoverage?: number | null;
  analystCoverage?: number | null;
  mathematicalCoverage?: number | null;
  uncoveredWeightPct?: number | null;
  horizon?: string;
  sensitivityOnly?: boolean;
  method?: string;
  reason?: string;
}
export interface ForecastAnalysis {
  schemaVersion: string;
  modelVersion?: string | null;
  configVersion?: string | null;
  spot: number | null;
  spotObservedAt?: string | null;
  asOf?: string | null;
  bias: string;
  dimensions: AnalysisDimension[];
  directionContributions?: {
    key: string;
    coverage: number | null;
    configuredWeight: number | null;
    coverageAdjustedWeight: number | null;
    effectiveWeight: number | null;
    contribution: number | null;
    reason?: string;
  }[];
  scenarios: ForecastScenario[];
  levels?: { support: number | null; resistance: number | null } | null;
  warnings: string[];
  constituents: ConstituentValuation[];
  candidates: OptionCandidate[];
  entryCutoffAt?: string | null;
  plannedExitAt?: string | null;
  executionStatus?: string | null;
  snapshotPolicy?: {
    executionStatus: 'planning-only' | 'live-ready' | 'unavailable';
    quoteAsOf?: string | null;
    sessionDate?: string | null;
    reason?: string | null;
    windowStart?: string | null;
    windowEnd?: string | null;
    tradeWindowEnd?: string | null;
  } | null;
  snapshotEvidence?: {
    source: string;
    batchId?: string | number | null;
    capturedAt?: string | null;
    reason?: string | null;
  } | null;
  quoteAsOf?: string | null;
  quoteObservedAt?: string | null;
  marketContext?: OptionsMarketContext | null;
  fundamentalRange?: FundamentalRange | null;
  modelInputs?: {
    riskFreeRate: number | null;
    dividendYield: number | null;
    roundTripCostPerLeg: number | null;
  } | null;
  referenceData?: {
    weights?: WeightReference | null;
    [key: string]: unknown;
  } | null;
  [key: string]: unknown;
}
export interface ForecastSummary {
  id: number;
  indexCode: IndexCode;
  mode: ForecastMode;
  status: string;
  jobRunId?: number | null;
  generatedAt: string;
  targetAt?: string | null;
  inputCutoffAt?: string | null;
  modelVersion?: string | null;
  errorMessage?: string | null;
  aiStatus?: string | null;
  jobStatus?: string | null;
  jobRunStatus?: string | null;
  ai?: { status: string } | null;
}
export interface ForecastOutcomePayload {
  status?: string;
  predictedBias?: string;
  baselineSpot?: number | null;
  targetAt?: string | null;
  actualClose?: number | null;
  actualReturnPct?: number | null;
  actualDirection?: string;
  directionCorrect?: boolean | null;
  observedHigh?: number | null;
  observedLow?: number | null;
  coverageType?: string;
  terminalSource?: string;
  pathStatus?: string;
  warning?: string;
  scenarios?: { id: string; terminalCovered: boolean | null; low: number | null; high: number | null }[];
  [key: string]: unknown;
}
export interface StrategyOutcomePayload {
  status?: string;
  netHypotheticalPnl?: number | null;
  grossHypotheticalPnl?: number | null;
  exitAt?: string | null;
  reason?: string;
  coverageType?: string;
  eventOrderCertain?: boolean;
  warning?: string;
  [key: string]: unknown;
}
export interface StrategyOutcomeRecord extends StrategyOutcomePayload {
  candidateId?: string;
  candidateKey?: string;
  payload?: StrategyOutcomePayload;
}
export interface ForecastDetail extends ForecastSummary {
  analysis: ForecastAnalysis | null;
  candidates?: OptionCandidate[];
  valuations?: ConstituentValuation[];
  ai?: {
    status: string;
    selection?: {
      scenarioId: string | null;
      scenarioReason?: string | null;
      recommendations: { side: StrategySide; riskTier: RiskTier; candidateId: string | null; reason: string }[];
    } | null;
    inputTokens?: number;
    outputTokens?: number;
    costUsd?: number | null;
    errorMessage?: string | null;
  } | null;
  outcome?: { status: string; payload: ForecastOutcomePayload; [key: string]: unknown } | null;
  strategyOutcomes?: StrategyOutcomeRecord[];
}
export interface ExchangeSession {
  sessionDate: string;
  exchange: string;
  isTradingDay: boolean;
  openTime: string | null;
  closeTime: string | null;
  isWeeklyExpiry: boolean;
  isMonthlyExpiry: boolean;
}
export interface OptionsMetadataImport {
  indexCode: IndexCode;
  effectiveDate: string;
  source: string;
  constituents: { symbol: string; weightPct: number }[];
  sessions: ExchangeSession[];
}
export interface OptionsMetadata {
  indices?: { code: IndexCode; name: string; [key: string]: unknown }[];
  constituentDates?: { indexCode: IndexCode; effectiveDate: string }[];
  calendarCoverage?: { indexCode: IndexCode; from: string; to: string; count: number }[];
  sessions?: (ExchangeSession & { indexCode: IndexCode; source?: string })[];
  [key: string]: unknown;
}

const BASE = '/api/india/options';
export class OptionsApiError extends Error {
  readonly status: number;
  constructor(status: number, message: string) {
    super(message);
    this.status = status;
    this.name = 'OptionsApiError';
  }
}
async function requestResponse(path: string, init?: RequestInit): Promise<Response> {
  const response = await authFetch(`${BASE}${path}`, init);
  if (!response.ok) {
    const text = await response.text();
    let message = text;
    try {
      const problem = JSON.parse(text);
      message = problem.detail || problem.message || problem.title || text;
    } catch { /* The server can return plain-text errors. */ }
    throw new OptionsApiError(response.status, response.status === 401
      ? 'Application sign-in is required. Sign in, then retry; broker login is separate.'
      : message || `Options request failed (${response.status}).`);
  }
  return response;
}
async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await requestResponse(path, init);
  if (response.status === 204) return undefined as T;
  return response.json();
}
function jsonBody(value: unknown): RequestInit {
  return { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(value) };
}
export const fetchOptionsConnection = () => request<BrokerConnection>('/connection');
export const startOptionsLogin = () => request<{ loginUrl: string }>('/connection/login', { method: 'POST' });
export const disconnectOptions = () => request<void>('/connection', { method: 'DELETE' });
export const refreshOptionChain = (indexCode: IndexCode, signal?: AbortSignal) =>
  request<OptionChainResult>(`/chain/refresh?${new URLSearchParams({ indexCode })}`, { method: 'POST', cache: 'no-store', signal });
export async function runIndexAnalysis(indexCode: IndexCode, slot: SlotId, requestId: string, expectedExpiry?: string, signal?: AbortSignal) {
  const response = await requestResponse('/analysis', {
    ...jsonBody({ indexCode, slot, requestId, expectedExpiry }), cache: 'no-store', signal,
  });
  const serverDate = Date.parse(response.headers.get('Date') ?? '');
  const receipt: AnalysisReceipt = {
    serverDate: Number.isFinite(serverDate) ? serverDate : null,
    wallTime: Date.now(), monotonicTime: globalThis.performance?.now() ?? 0,
  };
  const analysis: AnalysisResponse = await response.json();
  return { ...analysis, receipt };
}
export const fetchAnalysisHistory = (indexCode: IndexCode, slot: SlotId, signal?: AbortSignal) =>
  request<{ items: PredictionOutput[] }>(`/analysis/history?${new URLSearchParams({ indexCode, slot })}`, {
    cache: 'no-store', signal,
  });
export const fetchIndexFundamentals = (indexCode: IndexCode, quarterEnd?: string) =>
  request<IndexFundamentals>(`/fundamentals?${new URLSearchParams({
    indexCode, ...(quarterEnd ? { quarterEnd } : {}),
  })}`);
export const fetchIndexTechnicals = (indexCode: IndexCode) =>
  request<IndexTechnicals>(`/technicals?${new URLSearchParams({ indexCode })}`);
export const fetchOptionsMetadata = () => request<OptionsMetadata>('/metadata');
export const importOptionsMetadata = (data: OptionsMetadataImport) => request<unknown>('/metadata', jsonBody(data));
export const createOptionsForecast = (indexCode: IndexCode, mode: ForecastMode, requestId: string) =>
  request<{ id: number; jobRunId: number; status: string }>('/forecasts', jsonBody({ indexCode, mode, requestId }));
export const fetchOptionsForecasts = (indexCode: IndexCode, mode: ForecastMode) =>
  request<{ items: ForecastSummary[] }>(`/forecasts?${new URLSearchParams({ indexCode, mode })}`);
export const fetchLatestOptionsForecast = async (indexCode: IndexCode, mode: ForecastMode) =>
  (await request<{ items: ForecastSummary[] }>(`/forecasts?${new URLSearchParams({ indexCode, mode, limit: '1' })}`)).items[0] ?? null;
export const deleteForecast = (id: number) => request<void>(`/forecasts/${id}`, { method: 'DELETE' });
export async function fetchOptionsForecast(id: number): Promise<ForecastDetail> {
  const detail = await request<ForecastDetail>(`/forecasts/${id}`);
  if (!detail.analysis) return detail;
  return {
    ...detail,
    analysis: {
      ...detail.analysis,
      candidates: detail.analysis.candidates?.length ? detail.analysis.candidates : detail.candidates || [],
      constituents: detail.analysis.constituents?.length ? detail.analysis.constituents : detail.valuations || [],
    },
  };
}

export function validateMetadataImport(text: string): OptionsMetadataImport {
  const data = JSON.parse(text) as OptionsMetadataImport;
  const validDate = (value: unknown) => typeof value === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(value)
    && !Number.isNaN(Date.parse(value)) && new Date(value).toISOString().slice(0, 10) === value;
  const validTime = (value: unknown) => typeof value === 'string' && /^([01]\d|2[0-3]):[0-5]\d$/.test(value);
  if (!data || !['NIFTY50', 'SENSEX'].includes(data.indexCode) || !validDate(data.effectiveDate)
      || typeof data.source !== 'string' || !data.source.trim() || data.source.length > 500) {
    throw new Error('Provide NIFTY50/SENSEX, a valid effectiveDate (YYYY-MM-DD), and a source (1–500 characters).');
  }
  if (!Array.isArray(data.constituents) || !data.constituents.length || data.constituents.length > 200
      || data.constituents.some(c => !c || typeof c.symbol !== 'string' || !c.symbol.trim()
        || !Number.isFinite(c.weightPct) || c.weightPct <= 0 || c.weightPct > 100
        || Number(c.weightPct.toFixed(6)) !== c.weightPct)
      || new Set(data.constituents.map(c => c.symbol.trim().toUpperCase())).size !== data.constituents.length
      || Math.abs(data.constituents.reduce((sum, c) => sum + c.weightPct, 0) - 100) > 0.01 + 1e-9) {
    throw new Error('Supply unique official constituent symbols and positive weights with at most 6 decimal places totaling 100% (±0.01%). No weights are inferred.');
  }
  if (!Array.isArray(data.sessions) || !data.sessions.length || data.sessions.length > 2000
      || new Set(data.sessions.map(s => s?.sessionDate)).size !== data.sessions.length
      || data.sessions.some(s => !s || !validDate(s.sessionDate)
        || s.exchange !== (data.indexCode === 'NIFTY50' ? 'NSE' : 'BSE')
        || typeof s.isTradingDay !== 'boolean'
        || (s.isWeeklyExpiry !== undefined && typeof s.isWeeklyExpiry !== 'boolean')
        || (s.isMonthlyExpiry !== undefined && typeof s.isMonthlyExpiry !== 'boolean')
        || (s.isTradingDay && (!validTime(s.openTime) || !validTime(s.closeTime) || s.openTime! >= s.closeTime!))
        || (!s.isTradingDay && (s.isWeeklyExpiry || s.isMonthlyExpiry)))) {
    throw new Error('Supply unique valid sessions, NSE for NIFTY50/BSE for SENSEX, boolean flags, and trading-day openTime < closeTime in HH:mm IST. Holidays cannot be expiry sessions.');
  }
  return {
    ...data,
    sessions: data.sessions.map(s => ({
      ...s, isWeeklyExpiry: s.isWeeklyExpiry ?? false, isMonthlyExpiry: s.isMonthlyExpiry ?? false,
    })),
  };
}
