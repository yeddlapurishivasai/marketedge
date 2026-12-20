import { authFetch } from './api';

interface CatalogEntry {
  id: string;
  version: number;
  name: string;
  enabled: boolean;
}

export interface CatalogModel extends CatalogEntry {
  endpoint: string;
  deployment: string;
  baseModel?: string | null;
  keyConfigured: boolean;
  supported?: boolean;
  inputRate: number;
  outputRate: number;
  contextTokens: number;
  outputTokens: number;
}

export interface CatalogDestination extends CatalogEntry {
  botVersion: number;
  chatId: string;
  messageThreadId: number;
}

export interface PortfolioCatalog {
  models: CatalogModel[];
  botConfigured: boolean;
  botVersion: number;
  destinations: CatalogDestination[];
}

export interface TelegramIdentity {
  botVersion: number;
  botId: string;
  name: string | null;
  username: string | null;
  groupTitles: Record<string, string>;
}

export type CatalogModelWrite = Omit<CatalogModel, 'id' | 'keyConfigured'> & { id: string | null; apiKey?: string };
export type CatalogTopic = Omit<CatalogDestination, 'id' | 'enabled'> & { id: string | null };
export interface CatalogTopicTest { receipt: string; expiresAt: string }

const base = '/api/portfolios/catalog';
const unavailable = 'Shared settings are unavailable. Refresh and try again.';

async function request<T>(path: string, init: RequestInit = {}): Promise<T> {
  let response: Response;
  try {
    response = await authFetch(base + path, { ...init, cache: 'no-store', redirect: 'error' });
  } catch {
    throw new Error(unavailable);
  }
  // Never display upstream error bodies, which may contain credentials.
  if (!response.ok) {
    const messages: Record<number, string> = {
      400: path === '/models' ? 'Check the Azure Responses URL, deployment, key, prices and token limits.'
        : path === '/bot' ? 'Check the Telegram bot token format.'
        : 'Check the destination label and private topic link. Send another test before saving.',
      401: 'Sign in to MarketEdge to manage shared settings.',
      403: 'Sign in with a user account in the configured organization.',
      409: 'The settings changed or this entry already exists. Refresh and check before retrying.',
      422: path === '/models'
        ? 'Unsupported base model. If Deployment is an alias, enter the underlying model ID under Advanced, for example gpt-6.3-astra.'
        : 'Telegram did not confirm delivery. Check the topic and bot posting permissions before trying again.',
    };
    throw new Error(messages[response.status] ?? unavailable);
  }
  if (response.status === 204) return undefined as T;
  if (!response.headers.get('content-type')?.includes('json')) throw new Error(unavailable);
  try {
    return await response.json();
  } catch {
    throw new Error(unavailable);
  }
}

function write<T = void>(path: string, method: 'PUT' | 'POST', body: unknown) {
  return request<T>(path, { method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
}

function modelFields(model: CatalogModelWrite) {
  const { id, version, name, enabled, endpoint, deployment, inputRate, outputRate, contextTokens, outputTokens } = model;
  return { id, version, name, enabled, endpoint, deployment, baseModel: model.baseModel, inputRate, outputRate, contextTokens, outputTokens };
}

function topicFields(topic: CatalogTopic) {
  const { id, version, name, chatId, messageThreadId, botVersion } = topic;
  return { id, version, name, chatId, messageThreadId, botVersion };
}

export async function fetchPortfolioCatalog(signal?: AbortSignal): Promise<PortfolioCatalog> {
  const { models, destinations, botVersion, botConfigured } = await request<PortfolioCatalog>('', { signal });
  return {
    botVersion, botConfigured,
    models: models.map(model => ({ ...modelFields(model), id: model.id, keyConfigured: model.keyConfigured, supported: model.supported })),
    destinations: destinations.map(topic => ({
      ...topicFields(topic), id: topic.id, enabled: botConfigured && topic.botVersion === botVersion && topic.enabled,
    })),
  };
}

export async function fetchTelegramIdentity(signal: AbortSignal): Promise<TelegramIdentity> {
  const { botVersion, botId, name, username, groupTitles } =
    await request<TelegramIdentity>('/telegram-identity', { signal });
  return { botVersion, botId, name, username, groupTitles };
}

export const savePortfolioModel = (model: CatalogModelWrite) =>
  write('/models', 'PUT', { ...modelFields(model), apiKey: model.apiKey || undefined });

export const savePortfolioBot = (version: number, token: string) => write('/bot', 'PUT', { version, token });

export const testPortfolioTopic = (topic: CatalogTopic) =>
  write<CatalogTopicTest>('/destinations/test', 'POST', topicFields(topic));

export const confirmPortfolioTopic = (topic: CatalogTopic, receipt: string) =>
  write('/destinations', 'PUT', { destination: topicFields(topic), receipt });

export const disablePortfolioTopic = ({ id, version }: CatalogDestination) =>
  write(`/destinations/${encodeURIComponent(id)}/disable`, 'POST', { version });
