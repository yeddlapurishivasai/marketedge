import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';
import { renderToStaticMarkup } from 'react-dom/server';
import * as jsxRuntime from 'react/jsx-runtime';
import ts from 'typescript';

function transpile(file, require, globals = {}) {
  const source = readFileSync(new URL(`../src/${file}`, import.meta.url), 'utf8');
  const compiled = ts.transpileModule(source, {
    compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022, jsx: ts.JsxEmit.ReactJSX },
  }).outputText;
  const sandbox = { exports: {}, require, ...globals };
  vm.runInNewContext(compiled, sandbox);
  return sandbox.exports;
}

function loadApi(authFetch) {
  return transpile('portfolioOperationsApi.ts', id => {
    assert.equal(id, './api');
    return { authFetch };
  });
}

test('outbound setup accepts private topic links, sends numeric destinations only, and saves only a delivery receipt', async () => {
  const { parseTopicLink } = transpile('telegramTopicLink.ts', () => { throw new Error('Unexpected dependency'); });
  for (const link of ['https://t.me/c/1234567890/42', 'https://t.me/c/1234567890/42/88', 'https://t.me/c/1234567890/88?thread=42']) {
    assert.deepEqual({ ...parseTopicLink(link) }, { chatId: '-1001234567890', messageThreadId: 42 });
  }
  for (const link of ['https://t.me.evil.test/c/123/42', 'http://t.me/c/123/42', 'https://t.me/+invite', 'https://t.me/c/123/1', 'https://t.me/c/123/0', 'https://t.me/c/123/2147483648']) {
    assert.equal(parseTopicLink(link), null);
  }
  const calls = [];
  const proof = { receipt: 'A'.repeat(48), expiresAt: '2026-11-30T06:42:00Z' };
  const dest = { chatId: '-1001234567890', messageThreadId: 42, botVersion: 1, routeVersion: 0 };
  const api = loadApi(async (path, init) => {
    calls.push([path, init.method, JSON.parse(init.body)]);
    return path.endsWith('/test') ? Response.json(proof) : new Response(null, { status: 204 });
  });
  assert.equal((await api.testOutboundTopic('us', dest)).receipt, proof.receipt);
  await api.confirmOutboundTopic('us', dest, proof.receipt);
  await api.clearOutboundTopic('us', dest);
  assert.deepEqual(calls, [
    ['/api/portfolios/us/telegram/outbound/test', 'POST', dest],
    ['/api/portfolios/us/telegram/outbound/topic', 'PUT', { destination: dest, receipt: proof.receipt }],
    ['/api/portfolios/us/telegram/outbound/topic/remove', 'POST', { botVersion: 1, routeVersion: 0 }],
  ]);
});

test('Telegram test send and delivery health use only the owning portfolio and a caller request ID', async () => {
  const calls = [];
  const requestId = 'c0d59705-807e-4167-9960-b3fe73e84bd0';
  const summary = { pending: 2, failed: 1, uncertain: 1, lastSuccessAt: null };
  const api = loadApi(async (path, init) => {
    calls.push([path, init.method ?? 'GET', init.body, init.cache, init.redirect]);
    return Response.json(init.method ? { deliveryId: 'test-1', status: 'pending' } : summary);
  });
  assert.deepEqual(await api.fetchTelegramDeliveries('portfolio/one'), summary);
  assert.equal((await api.queueTelegramTest('portfolio/one', requestId)).status, 'pending');
  assert.deepEqual(calls, [
    ['/api/portfolios/portfolio%2Fone/telegram/deliveries', 'GET', undefined, 'no-store', 'error'],
    ['/api/portfolios/portfolio%2Fone/telegram/test', 'POST', JSON.stringify({ requestId }), 'no-store', 'error'],
  ]);
});

test('schedule opt-in uses its own owner endpoint, sends its version, and does not change Telegram', async () => {
  const calls = [];
  const update = { enabled: true, postCloseDelayMinutes: 45, version: 3 };
  const schedule = { ...update, status: 'ready', last: null, next: null, blockers: [], recent: [] };
  const api = loadApi(async (path, init) => {
    calls.push([path, init.method ?? 'GET', init.body]);
    return Response.json(init.method ? schedule : { ...schedule, enabled: false });
  });
  assert.equal((await api.fetchSwingSchedule('india-swing')).enabled, false);
  assert.deepEqual(await api.saveSwingSchedule('india-swing', update), schedule);
  assert.deepEqual(calls, [
    ['/api/portfolios/india-swing/schedule', 'GET', undefined],
    ['/api/portfolios/india-swing/schedule', 'PUT', JSON.stringify(update)],
  ]);
});

test('owner authorization and feature-unavailable errors never expose raw bodies or retry writes', async () => {
  for (const status of [401, 403, 404, 409, 503]) {
    let calls = 0;
    const api = loadApi(async () => {
      calls++;
      return Response.json({ detail: 'secret/token and private chat payload' }, { status });
    });
    await assert.rejects(api.queueTelegramTest('portfolio', 'test-1'), error =>
      error.status === status && !error.message.includes('secret/token'));
    assert.equal(calls, 1);
  }
  const api = loadApi(async () => new Response('<html>SPA fallback</html>', { headers: { 'Content-Type': 'text/html' } }));
  await assert.rejects(api.fetchSwingSchedule('portfolio'), error => error.status === 503);
});

const emptyTelegram = {
  portfolioId: 'india-swing', botConfigured: false, botUserId: null, linked: false, senderId: null,
  chatId: null, messageThreadId: null, heartbeatAt: null, botVersion: 0, routeVersion: 0,
  enabled: false, notifyPlans: false, notifyTrades: false,
};
const verifiedTelegram = {
  ...emptyTelegram, botConfigured: true, botUserId: '42', linked: true, senderId: '123', botVersion: 2, routeVersion: 3,
  chatId: '-100501', messageThreadId: 7, heartbeatAt: '2026-11-29T15:22:00Z',
};

test('Telegram settings readback strips any accidental credential fields, and writes them only to the scoped owner PUT', async () => {
  const calls = [];
  const fakeToken = 'synthetic-write-only';
  const api = loadApi(async (path, init) => {
    calls.push([path, init.method ?? 'GET', init.body]);
    return Response.json(path.endsWith('/challenge')
      ? { kind: JSON.parse(init.body).kind, code: 'synthetic-challenge', expiresAt: '2026-11-29T17:00:00Z' }
      : { ...emptyTelegram, token: fakeToken, rawUpdate: 'not for the UI' });
  });
  assert.deepEqual({ ...await api.fetchTelegramSettings('india-swing') }, emptyTelegram);
  const write = { botVersion: 0, routeVersion: 0, enabled: false, notifyPlans: false, notifyTrades: false, token: fakeToken };
  assert.deepEqual({ ...await api.saveTelegramSettings('india-swing', write) }, emptyTelegram);
  await api.issueTelegramChallenge('india-swing', 'owner', verifiedTelegram);
  await api.issueTelegramChallenge('us-swing', 'topic', verifiedTelegram);
  assert.deepEqual(calls, [
    ['/api/portfolios/india-swing/telegram/settings', 'GET', undefined],
    ['/api/portfolios/india-swing/telegram/settings', 'PUT', JSON.stringify(write)],
    ['/api/portfolios/india-swing/telegram/challenge', 'POST', JSON.stringify({ kind: 'owner', botVersion: 2, routeVersion: 3 })],
    ['/api/portfolios/us-swing/telegram/challenge', 'POST', JSON.stringify({ kind: 'topic', botVersion: 2, routeVersion: 3 })],
  ]);
  const wronglyScoped = loadApi(async () => Response.json(verifiedTelegram));
  await assert.rejects(wronglyScoped.fetchTelegramSettings('us-swing'), error => error.status === 404);
});

function loadUi(file, { state, challenge = null, calls = [], allowConfirm = true, testResult = null, onState = () => {} }) {
  const status = transpile('pages/PortfolioOperationsStatus.tsx', () => jsxRuntime);
  return transpile(`pages/${file}.tsx`, id => {
    switch (id) {
      case 'react/jsx-runtime': return jsxRuntime;
      case 'react': return { useCallback: fn => fn, useEffect() {}, useRef: current => ({ current }),
        useState: initial => [initial === null ? challenge : initial, onState] };
      case '../portfolioOperationsApi': return {
        saveTelegramSettings: (id, body) => calls.push(['telegram', id, body]),
        saveSwingSchedule: (id, body) => calls.push(['schedule', id, body]),
        extendPortfolioCalendar: (id, through) => calls.push(['calendar', id, through]),
        issueTelegramChallenge: (id, kind, body) => calls.push(['challenge', id, kind, body]),
        queueTelegramTest: async (id, requestId) => { calls.push(['test', id, requestId]); return testResult; },
      };
      case '../portfolioDisplay': return { displayMarket: market => market === 'india' ? 'India' : 'United States', displayTime: value => value };
      case './PortfolioOperationsStatus': return status;
      case './PortfolioOutboundTopic': return { PortfolioOutboundTopic: () => jsxRuntime.jsx('section', { children: 'Outbound topic setup' }) };
      case '../telegramTopicLink': return transpile('telegramTopicLink.ts', () => {});
      case './PortfolioTelegramDelivery': return {
        PortfolioTelegramDelivery: ({ canTest }) => jsxRuntime.jsx('button', { disabled: !canTest, children: 'Queue test message' }),
      };
      case './portfolioOperationsState': return {
        useOwnerOperations: () => ({ loading: false, pending: false, refresh() {}, write: action => action(), ...state }),
      };
      default: throw new Error(`Unexpected dependency ${id}`);
    }
  }, {
    confirm: () => allowConfirm,
    FormData: class {
      constructor(form) { this.values = form.values; }
      get(key) { return this.values[key] ?? null; }
      has(key) { return Object.hasOwn(this.values, key); }
    },
  });
}

test('calendar extension sends only the end date to the owning portfolio and never invokes workflows', async () => {
    const calls = [];
    const calendar = { portfolioId: 'india-swing', market: 'india', today: '2026-11-30', maxThrough: '2027-05-29',
      verifiedThrough: '2026-12-11', futureSessions: 9, requiredSessions: 10, watchlistReady: false };
    const api = loadApi(async (path, init) => {
      calls.push([path, init.method ?? 'GET', init.body, init.cache]);
      return Response.json(init.method ? { calendar, added: 13 } : calendar);
    });
    assert.deepEqual(await api.fetchPortfolioCalendar('india-swing'), calendar);
    assert.equal((await api.extendPortfolioCalendar('india-swing', '2026-12-31')).added, 13);
    assert.deepEqual(calls, [
      ['/api/portfolios/india-swing/calendar', 'GET', undefined, 'no-store'],
      ['/api/portfolios/india-swing/calendar/extend', 'POST', JSON.stringify({ through: '2026-12-31' }), 'no-store'],
    ]);
    for (const status of [400, 409, 503]) {
      const failed = loadApi(async () => Response.json({ title: 'private upstream response' }, { status }));
      await assert.rejects(failed.extendPortfolioCalendar('india-swing', '2026-12-31'),
        error => error.status === status && !error.message.includes('private upstream response'));
    }
  });

test('calendar settings show coverage warnings and an official-date extension without a trading action', () => {
    const calls = [];
    const calendar = { portfolioId: 'india-swing', market: 'india', today: '2026-11-30', maxThrough: '2027-05-29',
      verifiedThrough: '2026-12-11', futureSessions: 9, requiredSessions: 10, watchlistReady: false };
    const { PortfolioCalendarSettings } = loadUi('PortfolioCalendarSettings', { state: { data: calendar }, calls });
    const props = { id: 'india-swing', market: 'india', disabled: false };
    const element = PortfolioCalendarSettings(props);
    const html = renderToStaticMarkup(element);
    assert.match(html, /Exchange calendar/);
    assert.match(html, /Verified through<\/dt><dd>2026-12-11/);
    assert.match(html, /9 \/ 10 required/);
    assert.match(html, /at least 10 future verified sessions/);
    assert.match(html, /NSE/);
    assert.match(html, /<input(?=[^>]*type="date")(?=[^>]*name="through")(?=[^>]*value="2026-12-31")/);
    assert.match(html, /does not run a watchlist/);
    getForms(element)[0]({ preventDefault() {}, currentTarget: { values: { through: '2026-12-31' } } });
    assert.deepEqual(calls, [['calendar', 'india-swing', '2026-12-31']]);
    for (const state of [{ loading: true }, { pending: true }, { readError: 'Only the owner can manage this setting.' }]) {
      const ui = loadUi('PortfolioCalendarSettings', { state: { data: calendar, ...state } });
      const markup = renderToStaticMarkup(ui.PortfolioCalendarSettings(props));
      if (state.readError) assert.match(markup, /Only the owner/);
      else assert.match(markup, /<button[^>]*disabled=""[^>]*>(?:Verifying official dates\.\.\.|Extend from official calendar)<\/button>/);
    }
  });
function getForms(element) {
  if (Array.isArray(element)) return element.flatMap(getForms);
  if (!element?.props) return [];
  if (typeof element.type === 'function') return getForms(element.type(element.props));
  if (element.type === 'form') return [element.props.onSubmit];
  return getForms(element.props.children);
}

test('outbound setup explains direct testing and never asks for a listener or code before testing', () => {
  const { PortfolioOutboundTopic } = loadUi('PortfolioOutboundTopic', { state: {} });
  const html = renderToStaticMarkup(PortfolioOutboundTopic({
    id: 'india-swing', banner: 'India Swing', settings: { ...emptyTelegram, botConfigured: true }, disabled: false, write() {},
  }));
  assert.match(html, /India Swing topic link/);
  assert.match(html, /Send test message/);
  assert.match(html, /Saved destination:.*?Not set/);
  assert.doesNotMatch(html, /Generate owner link code|I saw the test/);
});

test('Telegram owner UI starts disabled, hides all controls on denied reads, and masks the token', () => {
  const { PortfolioTelegramSettings } = loadUi('PortfolioTelegramSettings', { state: { data: emptyTelegram } });
  const props = { id: 'india-swing', market: 'india', disabled: false };
  const html = renderToStaticMarkup(PortfolioTelegramSettings(props));
  assert.match(html, /India Swing/);
  assert.match(html, /<dt>Telegram<\/dt><dd>Disabled<\/dd>/);
  assert.match(html, /<input(?=[^>]*type="password")(?=[^>]*autoComplete="new-password")(?=[^>]*name="token")[^>]*>/i);
  assert.doesNotMatch(html, /name="token"[^>]*value=/);
  for (const label of ['Generate owner link code', 'Generate topic verification code', 'Queue test message']) {
    assert.match(html, new RegExp(`<button[^>]* disabled=""[^>]*>${label}</button>`));
  }
  assert.match(html, /<input(?=[^>]*disabled="")(?=[^>]*name="enabled")[^>]*>/);
  const denied = loadUi('PortfolioTelegramSettings', { state: { readError: 'Only the portfolio owner can manage this setting.' } });
  const unavailable = renderToStaticMarkup(denied.PortfolioTelegramSettings(props));
  assert.match(unavailable, /role="alert"/);
  assert.doesNotMatch(unavailable, /type="password"|Queue test message|Generate owner link code/);
});

test('private challenge is scoped to the current bot and route; US display shows the verified topic', () => {
  const settings = { ...verifiedTelegram, portfolioId: 'us-swing' };
  const challenge = { kind: 'topic', code: 'mock-topic-challenge', expiresAt: '2026-11-29T17:00:00Z', botVersion: 2, routeVersion: 3, linked: true };
  const props = { id: 'us-swing', market: 'us', disabled: false };
  const { PortfolioTelegramSettings } = loadUi('PortfolioTelegramSettings', { state: { data: settings }, challenge });
  const html = renderToStaticMarkup(PortfolioTelegramSettings(props));
  assert.match(html, /US Swing/);
  assert.match(html, /Verified group -100501, topic 7/);
  assert.match(html, /<code>\/bind mock-topic-challenge<\/code>/);
  assert.match(html, /not in General/);
  const stale = loadUi('PortfolioTelegramSettings', { state: { data: { ...settings, routeVersion: 4 } }, challenge });
  assert.doesNotMatch(renderToStaticMarkup(stale.PortfolioTelegramSettings(props)), /mock-topic-challenge/);
  const unlinked = { ...settings, linked: false, chatId: null, messageThreadId: null };
  const linking = loadUi('PortfolioTelegramSettings', { state: { data: unlinked }, challenge: { ...challenge, kind: 'owner', linked: false } });
  const linkingHtml = renderToStaticMarkup(linking.PortfolioTelegramSettings(props));
  assert.match(linkingHtml, /private chat with the bot/);
  assert.match(linkingHtml, /<code>\/link mock-topic-challenge<\/code>/);
});

test('rotation clears the form before sending and cannot enable Telegram; enabling a schedule is a separate confirmation', () => {
  const calls = [];
  const telegram = loadUi('PortfolioTelegramSettings', { state: { data: verifiedTelegram }, calls });
  const props = { id: 'india-swing', market: 'india', disabled: false };
  const [rotate, savePreferences] = getForms(telegram.PortfolioTelegramSettings(props));
  const event = values => ({ preventDefault() {}, currentTarget: { values, reset: () => calls.push('clear') } });
  rotate(event({ token: 'synthetic-new-token' }));
  savePreferences(event({ enabled: 'on', notifyPlans: 'on' }));
  const schedule = { enabled: false, postCloseDelayMinutes: 60, version: 4, status: 'disabled', blockers: [], recent: [], last: null, next: null };
  const declined = loadUi('PortfolioScheduleSettings', { state: { data: schedule }, calls, allowConfirm: false });
  getForms(declined.PortfolioScheduleSettings(props))[0](event({ enabled: 'on', postCloseDelayMinutes: '60' }));
  const accepted = loadUi('PortfolioScheduleSettings', { state: { data: schedule }, calls });
  getForms(accepted.PortfolioScheduleSettings(props))[0](event({ enabled: 'on', postCloseDelayMinutes: '60' }));
  assert.deepEqual(JSON.parse(JSON.stringify(calls)), [
    'clear',
    ['telegram', props.id, {
      botVersion: 2, routeVersion: 3, enabled: false, notifyPlans: false, notifyTrades: false, token: 'synthetic-new-token',
    }],
    ['telegram', props.id, { botVersion: 2, routeVersion: 3, enabled: true, notifyPlans: true, notifyTrades: false }],
    ['schedule', props.id, { enabled: true, postCloseDelayMinutes: 60, version: 4 }],
  ]);
});

test('enabled schedules show server blockers and recorded outcomes without promising another run', () => {
  const run = { session: '2026-11-27', slot: 'morning', dueAt: '2026-11-27T05:30:00Z', expiresAt: '2026-11-27T05:35:00Z',
    startedAt: null, finishedAt: null, status: 'missed', errorCode: 'no_worker_claim' };
  const next = { session: '2026-11-30', slot: 'watchlist', dueAt: '2026-11-30T11:00:00Z', expiresAt: '2026-11-30T11:05:00Z' };
  const attempt = { ...run, session: '2026-11-26', startedAt: '2026-11-26T05:31:00Z', status: 'failed', errorCode: 'market_data_unavailable' };
  const schedule = { enabled: true, postCloseDelayMinutes: 60, version: 4, status: 'error', last: run, next,
    blockers: ['missing_dedicated_executor_grant'], recent: [attempt] };
  const { PortfolioScheduleSettings } = loadUi('PortfolioScheduleSettings', { state: { data: schedule } });
  const html = renderToStaticMarkup(PortfolioScheduleSettings({ id: 'india-swing', market: 'india', disabled: false }));
  assert.match(html, /Next verified window<\/dt><dd>Nightly watchlist · 2026-11-30T11:00:00Z to 2026-11-30T11:05:00Z/);
  assert.match(html, /Blocked until prerequisites are met/);
  assert.match(html, /Scheduled paper fills require an executor grant/);
  assert.match(html, /do not need to enable this schedule to ask for a watchlist in chat/);
  assert.match(html, /Latest opportunity missed/);
  assert.match(html, /The host did not claim this window/);
  assert.match(html, /<th scope="row">2026-11-26<\/th><td>Morning paper run<\/td><td>Failed/);
  assert.doesNotMatch(html, /<th scope="row">2026-11-27/);
  assert.match(html, /India exchange calendar · Independent of Telegram/);
});

test('disabling a schedule does not hide durable attempts or duplicate the latest run', () => {
  const last = { session: '2026-11-27', slot: 'watchlist', dueAt: '2026-11-27T11:30:00Z', expiresAt: '2026-11-27T11:35:00Z',
    startedAt: '2026-11-27T11:31:00Z', finishedAt: '2026-11-27T11:32:00Z', status: 'succeeded', errorCode: null };
  const schedule = { enabled: false, postCloseDelayMinutes: 60, version: 4, status: 'disabled', last, next: null,
    blockers: [], recent: [last] };
  const { PortfolioScheduleSettings } = loadUi('PortfolioScheduleSettings', { state: { data: schedule } });
  const html = renderToStaticMarkup(PortfolioScheduleSettings({ id: 'india-swing', market: 'india', disabled: false }));
  assert.match(html, /Recent scheduled runs/);
  assert.match(html, /Next verified window<\/dt><dd>Schedule is disabled/);
  assert.equal((html.match(/<th scope="row">2026-11-27<\/th>/g) ?? []).length, 1);
});

test('delivery health distinguishes failed and uncertain sends, and no test is enabled on a disabled route', () => {
  const { PortfolioTelegramDelivery } = loadUi('PortfolioTelegramDelivery', {
    state: { data: { pending: 3, failed: 2, uncertain: 1, lastSuccessAt: null } },
  });
  const html = renderToStaticMarkup(PortfolioTelegramDelivery({ id: 'india-swing', canTest: false }));
  assert.match(html, /<dt>Pending<\/dt><dd>3<\/dd>/);
  assert.match(html, /<dt>Failed<\/dt><dd>2<\/dd>/);
  assert.match(html, /<dt>Uncertain<\/dt><dd>1<\/dd>/);
  assert.match(html, /<dt>Last success \(any notification\)<\/dt><dd>None recorded<\/dd>/);
  assert.match(html, /Check the topic before sending again/);
  assert.match(html, /<button[^>]* disabled=""[^>]*>Queue test message<\/button>/);
});

test('checking a test uses the accepted request ID and displays the returned status separately from delivery totals', async () => {
  const calls = [];
  const requestId = 'c0d59705-807e-4167-9960-b3fe73e84bd0';
  const test = { requestId, receipt: { deliveryId: 'test-1', status: 'pending' } };
  const testResult = { deliveryId: 'test-1', status: 'sent' };
  let updated;
  let operation;
  const { PortfolioTelegramDelivery } = loadUi('PortfolioTelegramDelivery', {
    calls, challenge: test, testResult, onState: value => { updated = value; },
    state: {
      data: { pending: 0, failed: 0, uncertain: 0, lastSuccessAt: '2026-11-29T15:22:00Z' },
      write: (send, _, onResult) => { operation = send().then(onResult); return operation; },
    },
  });
  const panel = PortfolioTelegramDelivery({ id: 'india-swing', canTest: true });
  const html = renderToStaticMarkup(panel);
  assert.match(html, /Test status: Queued/);
  assert.match(html, /Last success \(any notification\)/);
  function findCheck(element) {
    if (Array.isArray(element)) return element.map(findCheck).find(Boolean);
    if (!element?.props) return;
    if (element.type === 'button' && element.props.children === 'Check test status') return element.props.onClick;
    return findCheck(element.props.children);
  }
  findCheck(panel)();
  await operation;
  assert.deepEqual(calls, [['test', 'india-swing', requestId]]);
  assert.deepEqual({ ...updated }, { requestId, receipt: testResult });
});
