import type { PortfolioId, PortfolioPlanResult } from './portfoliosApi';
import type { Market } from './api';

const numberFormat = new Intl.NumberFormat(undefined, { maximumFractionDigits: 8 });
const timeFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });
const percentFormat = new Intl.NumberFormat(undefined, { style: 'percent', minimumFractionDigits: 2, maximumFractionDigits: 2 });
const signedPercentFormat = new Intl.NumberFormat(undefined, { style: 'percent', signDisplay: 'exceptZero', minimumFractionDigits: 2, maximumFractionDigits: 2 });

export function watchlistNotice({ created, targetSession, count }: PortfolioPlanResult) {
  const status = created ? 'Watchlist published' : 'Watchlist already prepared';
  return count === 0
    ? `${status} for ${targetSession}. No setups qualified.`
    : `${status} for ${targetSession} with ${count} ${count === 1 ? 'setup' : 'setups'}.`;
}

export function displayTime(value: string | null | undefined) {
  if (!value) return '—';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : timeFormat.format(date);
}

export function displayMarket(market: string) {
  switch (market.toLowerCase()) {
    case 'india':
    case 'in': return 'India';
    case 'us': return 'United States';
    default: return market;
  }
}

export function isPortfolioMarket(market: string | undefined): market is Market {
  return market === 'india' || market === 'us';
}

export const portfolioStrategies = {
  long_swing: 'Long Swing',
  long_intraday: 'Long Intraday',
  short_intraday: 'Short Intraday',
  index_derivatives_intraday: 'Index Derivatives Intraday',
} as const;
export type PortfolioStrategy = keyof typeof portfolioStrategies;

export function isPortfolioStrategy(value: string): value is PortfolioStrategy {
  return Object.prototype.hasOwnProperty.call(portfolioStrategies, value);
}

export function portfolioLink(market: Market, id?: PortfolioId) {
  const list = `/${market}/portfolios`;
  return id === undefined ? list : `${list}/${encodeURIComponent(id)}`;
}

export function displayNumber(value: number | null | undefined) {
  return value == null ? '—' : numberFormat.format(value);
}

export function moneyFormatter(currency: string) {
  const code = currency.toUpperCase();
  const format = /^[A-Z]{3}$/.test(code)
    ? new Intl.NumberFormat(code === 'INR' ? 'en-IN' : undefined, {
        style: 'currency', currency: code, maximumFractionDigits: 6,
      })
    : null;
  return (value: number | null | undefined) => value == null ? '—'
    : format ? format.format(value) : `${displayNumber(value)} ${currency}`.trim();
}

export function pnlTone(value: number | null): 'gain' | 'loss' | 'flat' {
  if (value == null || value === 0) return 'flat';
  return value > 0 ? 'gain' : 'loss';
}

export function positionReturn(pnl: number | null, entry: number, quantity: number) {
  const cost = entry * quantity;
  if (pnl == null || !Number.isFinite(pnl) || entry <= 0 || quantity <= 0 || !Number.isFinite(cost)) return '—';
  return signedPercentFormat.format(pnl / cost);
}

export function riskShareOfEquity(risk: number, equity: number | null) {
  if (!Number.isFinite(risk) || equity == null || !Number.isFinite(equity) || equity <= 0) return null;
  return percentFormat.format(risk / equity);
}

export function stopDistance(stop: number, last: number | null) {
  if (last == null || last <= 0 || !Number.isFinite(last) || !Number.isFinite(stop) || stop <= 0) return '—';
  if (stop === last) return 'At last price';
  return `${percentFormat.format(Math.abs(stop - last) / last)} ${stop < last ? 'below' : 'above'} last`;
}

const cashScale = 1_000_000n;
export const portfolioMoneyLimit = 1_000_000_000_000;

export function capitalEdit(input: string, initial: number, cash: number, mode: 'initial' | 'deposit' | 'withdrawal') {
  const parsed = /^(\d{1,13})(?:\.(\d{0,6}))?$/.exec(input.trim());
  if (!parsed) return { error: 'Enter a total from zero with up to six decimal places.' } as const;
  const micros = (value: number) => Number.isInteger(value) ? BigInt(value) * cashScale : BigInt(value.toFixed(6).replace('.', ''));
  const entered = BigInt(parsed[1]) * cashScale + BigInt((parsed[2] ?? '').padEnd(6, '0'));
  if (entered > BigInt(portfolioMoneyLimit) * cashScale)
    return { error: 'That amount exceeds the supported capital limit.' } as const;
  const delta = mode === 'initial' ? entered - micros(initial) : mode === 'deposit' ? entered : -entered;
  const nextCash = micros(cash) + delta;
  if (delta < 0n && nextCash < 0n) return { error: 'Not enough available cash for this withdrawal. Close positions first or enter a higher total.' } as const;
  if ((delta > 0n && nextCash > BigInt(portfolioMoneyLimit) * cashScale) || delta > BigInt(portfolioMoneyLimit) * cashScale)
    return { error: 'This change exceeds the supported balance limit.' } as const;
  return { amount: Number(delta) / Number(cashScale), cashAfter: Number(nextCash) / Number(cashScale) } as const;
}

export const isOpenPosition = (status: string) => status.toLowerCase() === 'open';
export const isActiveWatchItem = (status: string) => status.toLowerCase() === 'active';
export const isPendingCommand = (status: string) => status.toLowerCase() === 'pending';
