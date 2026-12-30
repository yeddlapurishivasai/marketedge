import { authFetch } from './api';

export type Broker = 'zerodha' | 'sahi';
export interface BrokerAccount {
  id: string;
  broker: Broker;
  label: string;
  maskedId: string | null;
  usesTotp: boolean;
  status: 'setup-required' | 'disconnected' | 'connected' | 'relogin-required';
  loginAt: string | null;
  expiresAt: string | null;
  isDataDefault: boolean;
}
export interface BrokerList { accounts: BrokerAccount[]; kiteRedirectUrl: string | null; sahiOrderAccountId: string | null }
interface Setup { broker: Broker; label: string; keyId: string; secret: string; usesTotp: boolean }

async function request(path: string, method: string, body?: Setup | { code?: string; allowOrders?: boolean }, signal?: AbortSignal) {
  const response = await authFetch(`/api/india/brokers${path}`, {
    method, signal, cache: 'no-store', redirect: 'error',
    ...(body && { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }),
  });
  if (!response.ok) {
    const problem = response.headers.get('content-type')?.includes('json') ? await response.json() : null;
    throw new Error(problem?.title || `Broker request failed (${response.status}).`);
  }
  return response;
}

export async function fetchBrokers(signal?: AbortSignal): Promise<BrokerList> {
  const data: BrokerList = await (await request('', 'GET', undefined, signal)).json();
  if (!Array.isArray(data?.accounts)) throw new Error('Invalid account list. Refresh and retry.');
  return data;
}
export const saveAccount = (setup: Setup, id?: string) => request(id ? `/${id}` : '', id ? 'PUT' : 'POST', setup);
export const disconnect = (id: string) => request(`/${id}/session`, 'DELETE');
export const removeAccount = (id: string) => request(`/${id}`, 'DELETE');
export const setDataDefault = (id: string) => request(`/${id}/data-default`, 'PUT');

export async function login(account: BrokerAccount, code?: string, allowOrders = false) {
  const result = await (await request(`/${account.id}/login`, 'POST', {
    code, ...(account.broker === 'sahi' && allowOrders && { allowOrders: true }),
  })).json();
  if (account.broker === 'sahi' && result.connected === true) return;
  if (account.broker === 'zerodha' && typeof result.loginUrl === 'string') {
    const url = new URL(result.loginUrl);
    if (url.origin === 'https://kite.zerodha.com' && url.pathname === '/connect/login' && !url.username && !url.password) {
      window.location.assign(url.href);
      return;
    }
  }
  throw new Error('Invalid broker login response. Please retry.');
}
