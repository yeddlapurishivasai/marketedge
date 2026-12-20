import { authFetch } from './api';
import type { PortfolioId } from './portfoliosApi';

interface Trade {
  id: string;
  at: string;
  kind: 'entry' | 'exit' | 'stop_move';
  ticker: string | null;
  quantity: number | null;
  price: number | null;
  fee: number | null;
  previousStop: number | null;
  stop: number | null;
  realizedPnl: number | null;
  reason: string | null;
  replacementReason: string | null;
}

interface ActivityDetail {
  id: string;
  at: string;
  kind: string;
  detail: string | null;
  amount: number | null;
}

export interface PortfolioActivityPage {
  timeZone: string;
  days: { date: string; trades: Trade[]; details: ActivityDetail[] }[];
  nextBefore: string | null;
}

export async function fetchPortfolioActivity(
  id: PortfolioId, before?: string, signal?: AbortSignal,
): Promise<PortfolioActivityPage> {
  const query = before ? `?before=${encodeURIComponent(before)}` : '';
  const response = await authFetch(`/api/portfolios/${encodeURIComponent(id)}/activity${query}`, { signal });
  if (!response.ok) throw new Error(response.status === 401 ? 'Sign in to view portfolio activity.'
    : response.status === 403 || response.status === 404 ? 'Portfolio activity is not available to this user.'
    : `Could not load portfolio activity (${response.status}).`);
  return response.json();
}
