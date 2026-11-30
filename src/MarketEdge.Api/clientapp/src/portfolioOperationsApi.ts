import { authFetch } from './api';
import type { PortfolioId } from './portfoliosApi';

export class PortfolioOperationsError extends Error {
  readonly status: number;

  constructor(status: number, message?: string) {
    super(message ?? (status === 401 ? 'Sign in to MarketEdge to manage this setting.'
      : status === 403 ? 'Only the portfolio owner can manage this setting.'
      : status === 404 || status === 501 || status === 503 ? 'This feature is not available here right now.'
      : status === 409 || status === 412 ? 'The saved state changed or a prerequisite is missing. Refresh and check the setup before retrying.'
      : status === 400 || status === 422 ? 'The request was not accepted. Check the fields and setup requirements.'
      : status === 429 ? 'Too many requests. Wait before trying again.'
      : 'MarketEdge could not complete the request.'));
    this.name = 'PortfolioOperationsError';
    this.status = status;
  }
}

export async function ownerOperationsRequest<T>(path: string, init?: RequestInit): Promise<T> {
  let response: Response;
  try {
    response = await authFetch(path, { ...init, cache: 'no-store', redirect: 'error' });
  } catch {
    throw new PortfolioOperationsError(0);
  }
  // Never display an upstream error body: it may contain a Telegram credential or message.
  if (!response.ok) throw new PortfolioOperationsError(response.status);
  if (response.status === 204) return undefined as T;
  if (!(response.headers.get('content-type') ?? '').includes('json')) throw new PortfolioOperationsError(503);
  try {
    return await response.json();
  } catch {
    throw new PortfolioOperationsError(0);
  }
}

export function ownerOperationsJson(method: 'POST' | 'PUT', payload: unknown): RequestInit {
  return { method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) };
}

export const portfolioOperationsPath = (id: PortfolioId) => `/api/portfolios/${encodeURIComponent(id)}`;

export interface SwingOpportunity {
  session: string;
  slot: string;
  dueAt: string;
  expiresAt: string;
}

export interface SwingScheduleJob extends SwingOpportunity {
  status: string;
  startedAt: string | null;
  finishedAt: string | null;
  errorCode: string | null;
}

export interface SwingScheduleUpdate {
  enabled: boolean;
  postCloseDelayMinutes: number;
  version: number;
}

export interface SwingSchedule extends SwingScheduleUpdate {
  watchlistClockIst?: string;
  status: string;
  last: SwingScheduleJob | null;
  next: SwingOpportunity | null;
  blockers: string[];
  recent?: SwingScheduleJob[];
}

export const fetchSwingSchedule = (id: PortfolioId, signal?: AbortSignal) =>
  ownerOperationsRequest<SwingSchedule>(`${portfolioOperationsPath(id)}/schedule`, { signal });

export const saveSwingSchedule = (id: PortfolioId, data: SwingScheduleUpdate) =>
  ownerOperationsRequest<SwingSchedule>(`${portfolioOperationsPath(id)}/schedule`, ownerOperationsJson('PUT', data));

export interface PortfolioCalendar {
  portfolioId: string;
  market: string;
  today: string;
  maxThrough: string;
  verifiedThrough: string | null;
  futureSessions: number;
  requiredSessions: number;
  watchlistReady: boolean;
}

export const fetchPortfolioCalendar = (id: PortfolioId, signal?: AbortSignal) =>
  ownerOperationsRequest<PortfolioCalendar>(`${portfolioOperationsPath(id)}/calendar`, { signal });

export async function extendPortfolioCalendar(id: PortfolioId, through: string) {
  try {
    return await ownerOperationsRequest<{ calendar: PortfolioCalendar; added: number }>(
      `${portfolioOperationsPath(id)}/calendar/extend`, ownerOperationsJson('POST', { through }));
  } catch (error) {
    if (error instanceof PortfolioOperationsError && error.status === 503)
      throw new PortfolioOperationsError(503, 'Official exchange dates could not be verified. No unverified dates were added. Try again later or request an administrator review.');
    if (error instanceof PortfolioOperationsError && error.status === 409)
      throw new PortfolioOperationsError(409, 'Official dates differ from saved sessions. No dates were changed. Ask an administrator to review the calendar.');
    if (error instanceof PortfolioOperationsError && error.status === 400)
      throw new PortfolioOperationsError(400, 'Choose a supported end date. The exchange must have published its holiday calendar for every requested year.');
    throw error;
  }
}

export interface TelegramDeliverySummary {
  pending: number;
  failed: number;
  uncertain: number;
  lastSuccessAt: string | null;
}

export interface TelegramTestReceipt {
  deliveryId: string;
  status: 'pending' | 'claimed' | 'sending' | 'sent' | 'failed' | 'uncertain' | 'canceled';
}

export const portfolioTelegramPath = (id: PortfolioId) => `${portfolioOperationsPath(id)}/telegram`;

export interface OutboundTopicDestination {
  chatId: string; messageThreadId: number; botVersion: number; routeVersion: number;
}

export interface TopicTestReceipt { receipt: string; expiresAt: string }

export async function testOutboundTopic(id: PortfolioId, destination: OutboundTopicDestination) {
  const r = await ownerOperationsRequest<TopicTestReceipt>(`${portfolioTelegramPath(id)}/outbound/test`,
    ownerOperationsJson('POST', destination)).catch(error => {
    if (error instanceof PortfolioOperationsError && error.status === 422)
      throw new PortfolioOperationsError(422, 'Telegram did not confirm delivery to that forum topic. Check the link and the bot’s posting permission.');
    if (error instanceof PortfolioOperationsError && error.status === 502)
      throw new PortfolioOperationsError(502, 'Delivery is unconfirmed. Check the intended topic before sending another test.');
    throw error;
  });
  if (!/^[0-9A-F]{48}$/.test(r?.receipt ?? '') || !Number.isFinite(Date.parse(r.expiresAt))) throw new PortfolioOperationsError(502);
  return r;
}

export const confirmOutboundTopic = (id: PortfolioId, destination: OutboundTopicDestination, receipt: string) =>
  ownerOperationsRequest<void>(`${portfolioTelegramPath(id)}/outbound/topic`, ownerOperationsJson('PUT', { destination, receipt }));

export const clearOutboundTopic = (id: PortfolioId, { botVersion, routeVersion }: TelegramVersions) =>
  ownerOperationsRequest<void>(`${portfolioTelegramPath(id)}/outbound/topic/remove`, ownerOperationsJson('POST', { botVersion, routeVersion }));

interface TelegramVersions {
  botVersion: number;
  routeVersion: number;
}

export interface TelegramSettingsWrite extends TelegramVersions {
  enabled: boolean;
  notifyPlans: boolean;
  notifyTrades: boolean;
  token?: string;
}

export interface TelegramSettings extends Omit<TelegramSettingsWrite, 'token'> {
  portfolioId: string;
  botConfigured: boolean;
  botUserId: string | null;
  linked: boolean;
  senderId: string | null;
  chatId: string | null;
  messageThreadId: number | null;
  heartbeatAt: string | null;
}

export interface TelegramChallenge {
  kind: 'owner' | 'topic';
  code: string;
  expiresAt: string;
}

function telegramSettingsView(value: TelegramSettings, id: PortfolioId): TelegramSettings {
  if (typeof value?.portfolioId !== 'string' || value.portfolioId.toLowerCase() !== String(id).toLowerCase()) {
    throw new PortfolioOperationsError(404);
  }
  const { portfolioId, botConfigured, botUserId, linked, senderId, chatId, messageThreadId, heartbeatAt,
    botVersion, routeVersion, enabled, notifyPlans, notifyTrades } = value;
  return { portfolioId, botConfigured, botUserId, linked, senderId, chatId, messageThreadId, heartbeatAt,
    botVersion, routeVersion, enabled, notifyPlans, notifyTrades };
}

export const fetchTelegramSettings = (id: PortfolioId, signal?: AbortSignal) =>
  ownerOperationsRequest<TelegramSettings>(`${portfolioTelegramPath(id)}/settings`, { signal }).then(value => telegramSettingsView(value, id));

export const saveTelegramSettings = (id: PortfolioId, data: TelegramSettingsWrite) =>
  ownerOperationsRequest<TelegramSettings>(`${portfolioTelegramPath(id)}/settings`, ownerOperationsJson('PUT', data))
    .then(value => telegramSettingsView(value, id));

export async function issueTelegramChallenge(id: PortfolioId, kind: TelegramChallenge['kind'], { botVersion, routeVersion }: TelegramVersions) {
  const result = await ownerOperationsRequest<TelegramChallenge>(`${portfolioTelegramPath(id)}/challenge`,
    ownerOperationsJson('POST', { kind, botVersion, routeVersion }));
  if (result?.kind !== kind || typeof result.code !== 'string' || !Number.isFinite(Date.parse(result.expiresAt))) {
    throw new PortfolioOperationsError(0);
  }
  return { kind, code: result.code, expiresAt: result.expiresAt };
}

export const fetchTelegramDeliveries = (id: PortfolioId, signal?: AbortSignal) =>
  ownerOperationsRequest<TelegramDeliverySummary>(`${portfolioTelegramPath(id)}/deliveries`, { signal });

export const queueTelegramTest = (id: PortfolioId, requestId: string) =>
  ownerOperationsRequest<TelegramTestReceipt>(`${portfolioTelegramPath(id)}/test`, ownerOperationsJson('POST', { requestId }));
