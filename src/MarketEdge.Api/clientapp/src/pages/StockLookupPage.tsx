import { useState, useEffect, useRef, useCallback, useContext } from 'react';
import { useParams, useNavigate } from 'react-router-dom';
import {
  createChart, ColorType, CandlestickSeries, HistogramSeries, LineSeries,
  type IChartApi, type ISeriesApi
} from 'lightweight-charts';
import type {
  Market, StockLookupDetail, LookupBar, LookupCandidate, LookupEpsForecast,
  LookupAnalyst, RecommendationPeriod, AiInvestmentAnalysisDetail
} from '../api';
import {
  searchLookup, fetchLookupDetail, fetchLookupBars, refreshStockData, runAiStockAnalysis
} from '../api';
import { formatMarketCap, formatPrice, currencySymbol } from '../format';
import { FundamentalsSection } from '../components/FundamentalsSection';
import { ChevronLeft, Search, RefreshCw, Loader2, ExternalLink, Sparkles, X } from 'lucide-react';
import { ThemeContext } from '../theme';

type Timeframe = 'daily' | 'weekly';
const EMA_PERIODS = [10, 20, 50, 200] as const;
const EMA_COLORS: Record<number, string> = { 10: '#3b82f6', 20: '#f59e0b', 50: '#a855f7', 200: '#ef4444' };

function ema(closes: { time: string; value: number }[], period: number) {
  const k = 2 / (period + 1);
  const out: { time: string; value: number }[] = [];
  let prev: number | undefined;
  closes.forEach((c, i) => {
    prev = prev === undefined ? c.value : c.value * k + prev * (1 - k);
    if (i >= period - 1) out.push({ time: c.time, value: prev });
  });
  return out;
}

// Prior resistance pivot: highest high of the N bars *before* the latest one (the level a
// breakout must clear). Swing uses 10 bars, positional 20 — matching the breakout engine.
const PIVOT_LOOKBACKS: { label: string; n: number; color: string }[] = [
  { label: 'Swing pivot (10)', n: 10, color: '#0ea5e9' },
  { label: 'Pos pivot (20)', n: 20, color: '#a855f7' },
];
function resistancePivot(bars: LookupBar[], n: number): number | null {
  const highs = bars.filter(b => b.high != null).map(b => b.high!);
  if (highs.length < n + 1) return null;
  const prior = highs.slice(highs.length - 1 - n, highs.length - 1);
  return prior.length ? Math.max(...prior) : null;
}

export function PriceChart({ bars, activeEmas, showPivot, theme, height, compact }: { bars: LookupBar[]; activeEmas: number[]; showPivot: boolean; theme: string; height?: number; compact?: boolean }) {
  const containerRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!containerRef.current || bars.length === 0) return;
    const dark = theme === 'dark';
    const textColor = dark ? '#cbd5e1' : '#334155';
    const gridColor = dark ? 'rgba(148,163,184,0.12)' : 'rgba(15,23,42,0.06)';

    const chart: IChartApi = createChart(containerRef.current, {
      autoSize: true,
      layout: { background: { type: ColorType.Solid, color: 'transparent' }, textColor },
      grid: { vertLines: { color: gridColor }, horzLines: { color: gridColor } },
      rightPriceScale: { borderColor: gridColor },
      timeScale: { borderColor: gridColor, timeVisible: false, rightOffset: compact ? 6 : 2 },
      crosshair: { mode: 0 },
    });

    const candle: ISeriesApi<'Candlestick'> = chart.addSeries(CandlestickSeries, {
      upColor: '#16a34a', downColor: '#ef4444', borderVisible: false,
      wickUpColor: '#16a34a', wickDownColor: '#ef4444',
    });
    candle.setData(bars
      .filter(b => b.open != null && b.high != null && b.low != null && b.close != null)
      .map(b => ({ time: b.date, open: b.open!, high: b.high!, low: b.low!, close: b.close! })));

    const volume: ISeriesApi<'Histogram'> = chart.addSeries(HistogramSeries, {
      priceFormat: { type: 'volume' }, priceScaleId: '',
    });
    volume.priceScale().applyOptions({ scaleMargins: { top: 0.82, bottom: 0 } });
    volume.setData(bars.filter(b => b.volume != null).map(b => ({
      time: b.date, value: b.volume!,
      color: (b.close ?? 0) >= (b.open ?? 0) ? 'rgba(22,163,74,0.45)' : 'rgba(239,68,68,0.45)',
    })));

    const closes = bars.filter(b => b.close != null).map(b => ({ time: b.date, value: b.close! }));
    for (const p of activeEmas) {
      const line = chart.addSeries(LineSeries, { color: EMA_COLORS[p], lineWidth: 2, priceLineVisible: false, lastValueVisible: false });
      line.setData(ema(closes, p));
    }

    if (showPivot) {
      for (const { n, color } of PIVOT_LOOKBACKS) {
        const price = resistancePivot(bars, n);
        if (price != null) candle.createPriceLine({
          price, color, lineWidth: 1, lineStyle: 0,
          axisLabelVisible: false, title: '',
        });
      }
    }

    chart.timeScale().fitContent();
    return () => chart.remove();
  }, [bars, activeEmas, showPivot, theme, compact]);

  const pivots = showPivot ? PIVOT_LOOKBACKS
    .map(p => ({ ...p, price: resistancePivot(bars, p.n) }))
    .filter(p => p.price != null) : [];
  return (
    <div style={{ position: 'relative' }}>
      {pivots.length > 0 && !compact && (
        <div style={{ position: 'absolute', top: 6, left: 8, zIndex: 2, display: 'flex', flexDirection: 'column', gap: 2,
          fontSize: '0.72rem', pointerEvents: 'none' }}>
          {pivots.map(p => (
            <span key={p.n} style={{ color: p.color }}>— {p.label}: {p.price!.toFixed(2)}</span>
          ))}
        </div>
      )}
      <div ref={containerRef} className="lookup-chart" style={height ? { height } : undefined} />
    </div>
  );
}

// Compact, self-loading chart card for grid/stacked "charts only" views. Loads daily bars,
// always shows pivot lines, and the title click bubbles up so callers can open a full lookup.
export function MiniSymbolChart({ market, symbol, label, onOpen }: { market: Market; symbol: string; label?: string; onOpen?: () => void }) {
  const [bars, setBars] = useState<LookupBar[]>([]);
  const [loading, setLoading] = useState(true);
  const { theme } = useContext(ThemeContext);
  useEffect(() => {
    let live = true;
    setLoading(true);
    fetchLookupBars(market, symbol, 'daily')
      .then(b => { if (live) setBars(b); })
      .catch(() => { if (live) setBars([]); })
      .finally(() => { if (live) setLoading(false); });
    return () => { live = false; };
  }, [market, symbol]);
  return (
    <div className="card" style={{ padding: 10 }}>
      <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: 4 }}>
        <button className="stock-link" style={{ fontWeight: 600 }} onClick={onOpen}>
          {symbol}{label ? ` · ${label}` : ''}
        </button>
        <span style={{ display: 'flex', gap: 8, fontSize: '0.7rem' }}>
          <span style={{ color: '#0ea5e9' }}>— S10</span>
          <span style={{ color: '#a855f7' }}>— P20</span>
        </span>
      </div>
      {loading ? <div className="loading" style={{ height: 220 }}><Loader2 size={16} className="spin" /></div>
        : bars.length === 0 ? <div className="empty-state" style={{ height: 220 }}><p className="empty-state-text">No bars</p></div>
        : <PriceChart bars={bars} activeEmas={[20, 50]} showPivot theme={theme} height={220} compact />}
    </div>
  );
}

function Metric({ label, value, tone }: { label: string; value: React.ReactNode; tone?: 'up' | 'down' }) {
  return (
    <div className="metric-card">
      <div className="metric-label">{label}</div>
      <div className={`metric-value ${tone ? `metric-${tone}` : ''}`}>{value}</div>
    </div>
  );
}

function Prop({ label, value }: { label: string; value: React.ReactNode }) {
  return (
    <div className="prop-row">
      <span className="prop-label">{label}</span>
      <span className="prop-value">{value ?? '—'}</span>
    </div>
  );
}

function fmtDate(d?: string | null): string {
  if (!d) return '—';
  const dt = new Date(d);
  return `${dt.getMonth() + 1}/${dt.getDate()}/${String(dt.getFullYear()).slice(-2)}`;
}

function EpsTable({ rows, market, periodLabel }: { rows: LookupEpsForecast[]; market: Market; periodLabel: string }) {
  const sym = currencySymbol(market);
  if (rows.length === 0) return <p className="muted-note">No estimates available.</p>;
  // Constant-P/E upside: price scales with EPS, so each period's implied price move vs the
  // current (nearest) period is (eps / currentEps - 1) * 100. Only meaningful when the
  // current-period consensus is positive.
  const base = rows[0]?.consensusEps;
  const hasBase = base != null && base > 0;
  return (
    <div className="table-scroll">
    <table className="table eps-table">
      <thead>
        <tr><th>Period</th><th>Consensus EPS</th><th>Upside @ const P/E</th><th>High</th><th>Low</th><th>Estimates</th><th>Revisions</th></tr>
      </thead>
      <tbody>
        {rows.map((r, i) => {
          const up = hasBase && r.consensusEps != null ? (r.consensusEps / (base as number) - 1) * 100 : null;
          return (
            <tr key={i}>
              <td>{fmtPeriod(r.periodEndDate)}</td>
              <td>{r.consensusEps != null ? `${sym}${r.consensusEps.toFixed(2)}` : '—'}</td>
              <td>
                {i === 0
                  ? <span className="muted-note">current</span>
                  : up != null
                    ? <span className={up >= 0 ? 'rev-up' : 'rev-down'}>{up >= 0 ? '+' : ''}{up.toFixed(1)}%</span>
                    : '—'}
              </td>
              <td>{r.highEps != null ? `${sym}${r.highEps.toFixed(2)}` : '—'}</td>
              <td>{r.lowEps != null ? `${sym}${r.lowEps.toFixed(2)}` : '—'}</td>
              <td>{r.numEstimates ?? '—'}</td>
              <td>
                <span className="rev-up">▲ {r.revisionsUp}</span>
                <span className="rev-down">▼ {r.revisionsDown}</span>
              </td>
            </tr>
          );
        })}
      </tbody>
      <caption className="muted-note" style={{ captionSide: 'bottom', textAlign: 'left', paddingTop: 4 }}>
        Upside assumes the current P/E is held constant — implied price moves in line with
        consensus EPS vs the current {periodLabel}.
      </caption>
    </table>
    </div>
  );
}

function fmtPeriod(d: string): string {
  const dt = new Date(d);
  return dt.toLocaleString('en-US', { month: 'short', year: 'numeric' });
}

// ─── Analyst Insights ────────────────────────────────────────────────────────
// Reimagined analyst section: price targets, recommendation distribution and the
// latest rating action. Renders gracefully when a stock has partial or no data.

const REC_BUCKETS = [
  { key: 'strongBuy', label: 'Strong Buy', color: '#15803d' },
  { key: 'buy', label: 'Buy', color: '#4ade80' },
  { key: 'hold', label: 'Hold', color: '#eab308' },
  { key: 'sell', label: 'Underperform', color: '#f97316' },
  { key: 'strongSell', label: 'Sell', color: '#dc2626' },
] as const;

// Map yfinance recommendationKey (e.g. "strong_buy") to a display label + color.
function consensusLabel(key?: string | null): { label: string; color: string } | null {
  if (!key) return null;
  const k = key.toLowerCase().replace(/[\s-]/g, '_');
  const map: Record<string, { label: string; color: string }> = {
    strong_buy: { label: 'Strong Buy', color: '#15803d' },
    buy: { label: 'Buy', color: '#16a34a' },
    outperform: { label: 'Outperform', color: '#16a34a' },
    overweight: { label: 'Overweight', color: '#16a34a' },
    hold: { label: 'Hold', color: '#ca8a04' },
    neutral: { label: 'Neutral', color: '#ca8a04' },
    underperform: { label: 'Underperform', color: '#ea580c' },
    underweight: { label: 'Underperform', color: '#ea580c' },
    sell: { label: 'Sell', color: '#dc2626' },
    strong_sell: { label: 'Strong Sell', color: '#b91c1c' },
  };
  return map[k] ?? { label: key.replace(/_/g, ' ').replace(/\b\w/g, c => c.toUpperCase()), color: 'var(--text-muted)' };
}

// Resolve yfinance's relative period label ('0m', '-1m'…) to a short month name.
function periodMonthLabel(period: string): string {
  const m = /^(-?\d+)m$/.exec(period.trim());
  if (!m) return period;
  const d = new Date();
  d.setMonth(d.getMonth() + parseInt(m[1], 10));
  return d.toLocaleString('en-US', { month: 'short' });
}

// yfinance abbreviates the rating action; expand to a readable label.
function actionLabel(action?: string | null): string | null {
  if (!action) return null;
  const map: Record<string, string> = {
    main: 'Maintains', up: 'Upgrade', down: 'Downgrade',
    init: 'Initiated', reit: 'Reiterates',
  };
  return map[action.toLowerCase()] ?? action.replace(/\b\w/g, c => c.toUpperCase());
}

function PriceTargetsCard({ analyst, currentPrice, market }:
  { analyst: LookupAnalyst; currentPrice?: number | null; market: Market }) {
  const sym = currencySymbol(market);
  const low = analyst.targetLowPrice ?? null;
  const mean = analyst.targetMeanPrice ?? null;
  const high = analyst.targetHighPrice ?? null;
  const hasTargets = low != null || mean != null || high != null;

  const fmt = (v?: number | null) => v == null ? '—' : `${sym}${v.toLocaleString(undefined, { maximumFractionDigits: 2 })}`;
  const pct = (mean != null && currentPrice && currentPrice > 0)
    ? (mean / currentPrice - 1) * 100 : null;

  // Position a value on the low→high track (0–100%).
  const span = (low != null && high != null && high > low) ? high - low : null;
  const posOf = (v?: number | null) => (span != null && low != null && v != null)
    ? Math.min(100, Math.max(0, ((v - low) / span) * 100)) : null;

  return (
    <div className="analyst-card">
      <div className="analyst-card-title">Analyst Price Targets</div>
      {!hasTargets ? (
        <p className="muted-note">No price target data available.</p>
      ) : (
        <>
          <div className="pt-avg">
            <span className="pt-avg-value">{fmt(mean)}</span>
            <span className="muted-note"> average target</span>
            {pct != null && (
              <span className={pct >= 0 ? 'rev-up' : 'rev-down'} style={{ marginLeft: 8 }}>
                {pct >= 0 ? '+' : ''}{pct.toFixed(1)}% vs current
              </span>
            )}
          </div>
          {span != null ? (
            <div className="pt-track">
              {posOf(currentPrice) != null && (
                <div className="pt-marker pt-marker-current" style={{ left: `${posOf(currentPrice)}%` }} title={`Current ${fmt(currentPrice)}`} />
              )}
              {posOf(mean) != null && (
                <div className="pt-marker pt-marker-avg" style={{ left: `${posOf(mean)}%` }} title={`Average ${fmt(mean)}`} />
              )}
            </div>
          ) : <div className="pt-track pt-track-flat" />}
          <div className="pt-scale">
            <div><div className="pt-scale-label">Low</div><div className="pt-scale-val">{fmt(low)}</div></div>
            <div style={{ textAlign: 'center' }}>
              <div className="pt-scale-label">Current</div>
              <div className="pt-scale-val">{fmt(currentPrice)}</div>
            </div>
            <div style={{ textAlign: 'right' }}><div className="pt-scale-label">High</div><div className="pt-scale-val">{fmt(high)}</div></div>
          </div>
        </>
      )}
    </div>
  );
}

function RecommendationsCard({ recommendations }: { recommendations: RecommendationPeriod[] }) {
  const periods = (recommendations ?? []).filter(p =>
    (p.strongBuy + p.buy + p.hold + p.sell + p.strongSell) > 0);
  // Oldest → newest so the trend reads left-to-right like a timeline.
  const ordered = [...periods].reverse();

  return (
    <div className="analyst-card">
      <div className="analyst-card-title">Analyst Recommendations</div>
      {ordered.length === 0 ? (
        <p className="muted-note">No recommendation data available.</p>
      ) : (
        <>
          <div className="rec-bars">
            {ordered.map((p, i) => {
              const total = p.strongBuy + p.buy + p.hold + p.sell + p.strongSell;
              return (
                <div className="rec-bar-col" key={i}>
                  <div className="rec-bar-total">{total}</div>
                  <div className="rec-bar">
                    {REC_BUCKETS.map(b => {
                      const v = p[b.key] as number;
                      if (!v) return null;
                      return <div key={b.key} style={{ height: `${(v / total) * 100}%`, background: b.color }} title={`${b.label}: ${v}`} />;
                    })}
                  </div>
                  <div className="rec-bar-label">{periodMonthLabel(p.period)}</div>
                </div>
              );
            })}
          </div>
          <div className="rec-legend">
            {REC_BUCKETS.map(b => (
              <span key={b.key} className="rec-legend-item">
                <span className="rec-dot" style={{ background: b.color }} />{b.label}
              </span>
            ))}
          </div>
        </>
      )}
    </div>
  );
}

function LatestRatingCard({ analyst }: { analyst: LookupAnalyst }) {
  const consensus = consensusLabel(analyst.consensusRating);
  const grade = analyst.latestRatingGrade;
  const hasAny = consensus || grade || analyst.numAnalysts != null;

  return (
    <div className="analyst-card">
      <div className="analyst-card-title">What Analysts Are Saying</div>
      {!hasAny ? (
        <p className="muted-note">No rating data available.</p>
      ) : (
        <div className="prop-grid" style={{ marginTop: 4 }}>
          {consensus && (
            <div className="prop-row">
              <span className="prop-label">Consensus</span>
              <span className="prop-value">
                <span className="rating-badge" style={{ background: consensus.color }}>{consensus.label}</span>
              </span>
            </div>
          )}
          {analyst.numAnalysts != null && (
            <div className="prop-row"><span className="prop-label">Analysts covering</span><span className="prop-value">{analyst.numAnalysts}</span></div>
          )}
          {grade && (
            <div className="prop-row">
              <span className="prop-label">Latest rating</span>
              <span className="prop-value">
                <span className="rating-badge" style={{ background: consensusLabel(grade)?.color ?? 'var(--text-muted)' }}>{grade}</span>
              </span>
            </div>
          )}
          {analyst.latestRatingFirm && (
            <div className="prop-row"><span className="prop-label">Firm</span><span className="prop-value">{analyst.latestRatingFirm}</span></div>
          )}
          {analyst.latestRatingAction && (
            <div className="prop-row"><span className="prop-label">Action</span><span className="prop-value">{actionLabel(analyst.latestRatingAction)}</span></div>
          )}
          {analyst.latestRatingDate && (
            <div className="prop-row"><span className="prop-label">Rating date</span><span className="prop-value">{fmtDate(analyst.latestRatingDate)}</span></div>
          )}
        </div>
      )}
    </div>
  );
}

function AnalystInsights({ detail, market }: { detail: StockLookupDetail; market: Market }) {
  const a = detail.analyst;
  if (!a) return null;
  return (
    <div className="lookup-section">
      <h2 className="section-title">
        Analyst Insights
        {a.asOfDate && <span className="pill">As of {fmtDate(a.asOfDate)}</span>}
      </h2>
      <div className="analyst-grid">
        <PriceTargetsCard analyst={a} currentPrice={detail.technical?.close} market={market} />
        <RecommendationsCard recommendations={a.recommendations} />
        <LatestRatingCard analyst={a} />
      </div>
    </div>
  );
}

/**
 * Self-contained stock detail view: loads the symbol's detail + bars and renders the
 * chart, metric cards, properties and analyst/EPS tables. Reused by the full Stock Lookup
 * page and by the StockLookupModal (so clicking a row never disturbs the list scroll).
 */
export function StockDetailView({ market, symbol }: { market: Market; symbol: string }) {
  const { theme } = useContext(ThemeContext);

  const [detail, setDetail] = useState<StockLookupDetail | null>(null);
  const [bars, setBars] = useState<LookupBar[]>([]);
  const [timeframe, setTimeframe] = useState<Timeframe>('daily');
  const [activeEmas, setActiveEmas] = useState<number[]>([20]);
  const [showPivot, setShowPivot] = useState(true);
  const [loading, setLoading] = useState(false);
  const [refreshing, setRefreshing] = useState(false);
  const [analyzing, setAnalyzing] = useState(false);
  const [aiResult, setAiResult] = useState<AiInvestmentAnalysisDetail | null>(null);
  const [aiError, setAiError] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  const loadBars = useCallback(async (tf: Timeframe) => {
    try { setBars(await fetchLookupBars(market, symbol, tf)); } catch { setBars([]); }
  }, [market, symbol]);

  useEffect(() => {
    let active = true;
    (async () => {
      setLoading(true); setError(null); setDetail(null); setBars([]);
      try {
        const d = await fetchLookupDetail(market, symbol);
        if (!active) return;
        setDetail(d);
        await loadBars(timeframe);
      } catch (e) {
        if (!active) return;
        setDetail(null); setBars([]);
        setError(e instanceof Error ? e.message : 'Lookup failed');
      }
      if (active) setLoading(false);
    })();
    return () => { active = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [market, symbol]);

  // Reload bars when the timeframe changes for the loaded symbol.
  useEffect(() => {
    if (detail) loadBars(timeframe);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [timeframe]);

  const toggleEma = (p: number) =>
    setActiveEmas(prev => prev.includes(p) ? prev.filter(x => x !== p) : [...prev, p].sort((a, b) => a - b));

  const refresh = async () => {
    if (!detail) return;
    setRefreshing(true);
    try {
      await refreshStockData(market, detail.symbol);
      // Re-ingest (bars + technical + fundamentals) and rescore run on the worker; poll the
      // symbol detail a few times so the view picks up the refreshed data.
      for (let i = 0; i < 12; i++) {
        await new Promise(r => setTimeout(r, 2500));
        const d = await fetchLookupDetail(market, detail.symbol);
        setDetail(d);
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Refresh failed');
    }
    setRefreshing(false);
  };

  const runAnalysis = async () => {
    if (!detail) return;
    setAnalyzing(true);
    setAiError(null);
    try {
      setAiResult(await runAiStockAnalysis(market, detail.symbol));
    } catch (e) {
      setAiError(e instanceof Error ? e.message : 'AI analysis failed');
    } finally {
      setAnalyzing(false);
    }
  };

  const t = detail?.technical;
  const a = detail?.analyst;
  const dayTone = t?.dayPct == null ? undefined : t.dayPct >= 0 ? 'up' : 'down';
  const tvSymbol = detail ? `${detail.exchange ?? ''}:${detail.symbol}` : '';

  if (loading && !detail) {
    return <div className="loading"><div className="spinner" /> Loading {symbol}…</div>;
  }
  if (error) return <div className="lookup-error">{error}</div>;
  if (!detail) return null;

  return (
    <div className="lookup-body">
      {/* Header card */}
      <div className="card lookup-id-card">
        <div className="lookup-id-top">
          <span className="lookup-market-tag">{detail.market.toUpperCase()}</span>
          {detail.exchange && (
            <a
              className="tv-link"
              href={`https://www.tradingview.com/symbols/${encodeURIComponent(tvSymbol)}/`}
              target="_blank" rel="noreferrer"
            >
              TradingView <ExternalLink size={12} />
            </a>
          )}
          {t?.asOfDate && <span className="as-of">As Of {fmtDate(t.asOfDate)}</span>}
        </div>
        <h2 className="lookup-symbol">
          {detail.symbol} <span className="lookup-company">{detail.companyName}</span>
        </h2>
        <div className="lookup-sector">
          {detail.broadSector && <span>{detail.broadSector}</span>}
          {detail.industry && <span> · {detail.industry}</span>}
        </div>

        <div className="analyst-refresh">
          <div>
            <div className="section-title" style={{ margin: 0 }}>Stock Actions</div>
            <p className="muted-note">Refresh source data or generate this week's sourced investment analysis.</p>
          </div>
          <div className="lookup-action-buttons">
            <button data-admin className="btn" onClick={refresh} disabled={refreshing || analyzing}>
              {refreshing ? <Loader2 size={16} className="spin-icon" /> : <RefreshCw size={16} />}
              {refreshing ? 'Refreshing…' : 'Refresh'}
            </button>
            <button data-admin className="btn btn-primary" onClick={runAnalysis} disabled={refreshing || analyzing}>
              {analyzing ? <Loader2 size={16} className="spin-icon" /> : <Sparkles size={16} />}
              {analyzing ? 'Analyzing…' : 'Force AI Analysis'}
            </button>
          </div>
        </div>
      </div>

      {aiError && <div className="lookup-error">{aiError}</div>}
      {aiResult && (
        <section className="card ai-analysis-card">
          <div className="ai-analysis-head">
            <div>
              <h2 className="section-title">AI Investment Analysis</h2>
              <span className="cell-muted">{aiResult.metadata.weekNumber} · {aiResult.metadata.model}</span>
            </div>
            <div className="ai-cost-summary">
              <span>${aiResult.metadata.cost.totalCostUsd.toFixed(4)} / stock</span>
              <span>${aiResult.metadata.cost.projected1000TickersCostUsd.toFixed(2)} / 1,000</span>
            </div>
          </div>
          <details className="ai-analysis-json" open>
            <summary>Analysis report</summary>
            <pre>{JSON.stringify(aiResult.analysis, null, 2)}</pre>
          </details>
        </section>
      )}

      {/* Chart */}
      <div className="card lookup-chart-card">
        <div className="chart-toolbar">
          <div className="seg-toggle">
            <button className={timeframe === 'daily' ? 'on' : ''} onClick={() => setTimeframe('daily')}>DAILY</button>
            <button className={timeframe === 'weekly' ? 'on' : ''} onClick={() => setTimeframe('weekly')}>WEEKLY</button>
          </div>
          <div className="ema-toggle">
            {EMA_PERIODS.map(p => (
              <button
                key={p}
                className={activeEmas.includes(p) ? 'on' : ''}
                style={activeEmas.includes(p) ? { borderColor: EMA_COLORS[p], color: EMA_COLORS[p] } : undefined}
                onClick={() => toggleEma(p)}
              >EMA {p}</button>
            ))}
            <button className={showPivot ? 'on' : ''}
              style={showPivot ? { borderColor: '#0ea5e9', color: '#0ea5e9' } : undefined}
              onClick={() => setShowPivot(v => !v)}
              title="Prior 10/20-bar resistance (breakout pivot)">PIVOT</button>
          </div>
        </div>
        {bars.length === 0
          ? <div className="empty-state"><p className="empty-state-text">No price bars for this symbol.</p></div>
          : <PriceChart bars={bars} activeEmas={activeEmas} showPivot={showPivot} theme={theme} />}
      </div>

      {/* Metric cards */}
      <div className="metric-grid">
        <Metric label="CLOSE" value={t?.close != null ? formatPrice(t.close, market) : '—'} />
        <Metric label="DAY %" value={t?.dayPct != null ? `${t.dayPct.toFixed(2)}%` : '—'} tone={dayTone} />
        <Metric label="RS" value={t?.rs ?? '—'} />
        <Metric label="RS 1D" value={t?.rs1d ?? '—'} />
        <Metric label="RS 1W" value={t?.rs1w ?? '—'} />
        <Metric label="RS 1M" value={t?.rs1m ?? '—'} />
        <Metric label="RS 3M" value={t?.rs3m ?? '—'} />
        <Metric label="RS 6M" value={t?.rs6m ?? '—'} />
      </div>
      <div className="metric-grid">
        <Metric label="CONSENSUS RATING" value={a?.consensusRating ?? '—'} />
        <Metric label="CURRENT QUARTER EPS" value={a?.currentQuarterEps != null ? a.currentQuarterEps.toFixed(2) : '—'} />
        <Metric label="NEXT QUARTER EPS" value={a?.nextQuarterEps != null ? a.nextQuarterEps.toFixed(2) : '—'} />
        <Metric label="CURRENT YEAR EPS" value={a?.currentYearEps != null ? a.currentYearEps.toFixed(2) : '—'} />
        <Metric label="NEXT YEAR EPS" value={a?.nextYearEps != null ? a.nextYearEps.toFixed(2) : '—'} />
      </div>

      {/* Properties */}
      <div className="card prop-grid">
        <Prop label="Exchange" value={detail.exchange} />
        <Prop label="Market Cap" value={t?.marketCap != null ? formatMarketCap(t.marketCap, market) : '—'} />
        <Prop label="52W High" value={t?.high52w != null ? formatPrice(t.high52w, market) : '—'} />
        <Prop label="From 52W High" value={t?.from52wHigh != null ? `${t.from52wHigh.toFixed(2)}%` : '—'} />
        <Prop label="Open" value={t?.open != null ? formatPrice(t.open, market) : '—'} />
        <Prop label="High" value={t?.high != null ? formatPrice(t.high, market) : '—'} />
        <Prop label="Low" value={t?.low != null ? formatPrice(t.low, market) : '—'} />
        <Prop label="Options" value={detail.isFno ? 'Yes' : 'No'} />
        <Prop label="Active" value={detail.active ? 'Yes' : 'No'} />
        <Prop label="RS Type" value={t?.rsType} />
        <Prop label="RS Date" value={t?.rsDate ? fmtDate(t.rsDate) : '—'} />
        <Prop label="Bars Available" value={detail.barsAvailable ?? '—'} />
        <Prop label="Scanner Hits" value={t?.scannerHits ?? '—'} />
        <Prop label="Last Scanner Hit" value={t?.lastScannerHit ? fmtDate(t.lastScannerHit) : '—'} />
      </div>

      {/* Reported fundamentals + reported-EPS history + AI signals/note. */}
      <FundamentalsSection market={market} symbol={detail.symbol} />

      {/* Analyst insights: price targets, recommendations, latest rating. */}
      <AnalystInsights detail={detail} market={market} />

      <div className="lookup-section">
        <h2 className="section-title">Quarterly EPS Forecasts <span className="pill">{detail.quarterlyEps.length} rows</span></h2>
        <EpsTable rows={detail.quarterlyEps} market={market} periodLabel="quarter" />
      </div>
      <div className="lookup-section">
        <h2 className="section-title">Yearly EPS Forecasts <span className="pill">{detail.yearlyEps.length} rows</span></h2>
        <EpsTable rows={detail.yearlyEps} market={market} periodLabel="year" />
      </div>
    </div>
  );
}

/**
 * Stock detail shown as a modal/popup overlay. Opening it from the Stocks list keeps the
 * list mounted underneath, so scroll position and search state are preserved.
 */
export function StockLookupModal({ market, symbol, onClose }: { market: Market; symbol: string; onClose: () => void }) {
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') onClose(); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [onClose]);

  return (
    <div className="modal-overlay" onClick={onClose}>
      <div className="modal lookup-modal" onClick={e => e.stopPropagation()}>
        <div className="modal-header">
          <h3 className="modal-title">{symbol} Lookup</h3>
          <button className="modal-close" onClick={onClose}><X size={18} /></button>
        </div>
        <div className="modal-body">
          <StockDetailView market={market} symbol={symbol} />
        </div>
      </div>
    </div>
  );
}

export default function StockLookupPage() {
  const { market: routeMarket, symbol: routeSymbol } = useParams<{ market: string; symbol?: string }>();
  const navigate = useNavigate();

  const [market, setMarket] = useState<Market>((routeMarket as Market) || 'us');
  const [query, setQuery] = useState(routeSymbol ? decodeURIComponent(routeSymbol) : '');
  const [suggestions, setSuggestions] = useState<LookupCandidate[]>([]);

  useEffect(() => {
    if (routeMarket) setMarket(routeMarket as Market);
  }, [routeMarket]);

  // Lightweight autocomplete.
  useEffect(() => {
    const q = query.trim();
    if (q.length < 1 || q === routeSymbol) { setSuggestions([]); return; }
    const id = setTimeout(async () => {
      try { setSuggestions(await searchLookup(market, q)); } catch { /* ignore */ }
    }, 220);
    return () => clearTimeout(id);
  }, [query, market, routeSymbol]);

  const go = (sym: string) => {
    const s = sym.trim();
    if (s) { setSuggestions([]); navigate(`/${market}/lookup/${encodeURIComponent(s)}`); }
  };

  return (
    <div className="page">
      <div className="lookup-header-bar">
        <div>
          <button className="back-link" onClick={() => navigate(`/${market}/stocks`)}>
            <ChevronLeft size={16} /> Stocks
          </button>
          <h1 className="page-title" style={{ marginBottom: 2 }}>Stock Lookup</h1>
          <p className="page-subtitle">Search by symbol or company name, then inspect the chart and stock properties.</p>
        </div>
        <form className="lookup-search" onSubmit={e => { e.preventDefault(); go(query); }}>
          <div className="lookup-search-input">
            <input
              value={query}
              onChange={e => setQuery(e.target.value)}
              placeholder="Symbol or company"
              autoFocus
            />
            {suggestions.length > 0 && (
              <ul className="lookup-suggestions">
                {suggestions.map(s => (
                  <li key={s.symbol} onMouseDown={() => go(s.symbol)}>
                    <strong>{s.symbol}</strong> <span>{s.companyName}</span>
                  </li>
                ))}
              </ul>
            )}
          </div>
          <select value={market} onChange={e => setMarket(e.target.value as Market)}>
            <option value="us">US</option>
            <option value="india">India</option>
          </select>
          <button type="submit" className="btn btn-primary">
            <Search size={16} /> Search
          </button>
        </form>
      </div>

      {routeSymbol
        ? <StockDetailView market={market} symbol={decodeURIComponent(routeSymbol)} />
        : (
          <div className="empty-state" style={{ marginTop: 40 }}>
            <div className="empty-state-icon">🔎</div>
            <p className="empty-state-text">Search a symbol to begin.</p>
          </div>
        )}
    </div>
  );
}
