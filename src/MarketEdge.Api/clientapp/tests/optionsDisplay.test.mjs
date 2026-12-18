import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import test from 'node:test';
import vm from 'node:vm';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import ts from 'typescript';

const require = createRequire(import.meta.url);
const compiled = new Map();
function loadDisplay({ hooks, api = {}, router = {}, window, timers = {}, technical = false, chain = false, analysis = false } = {}) {
  const charts = new Map();
  const chartModule = new Proxy({}, { get: (_, name) => {
    if (!charts.has(name)) {
      const component = ({ children }) => React.createElement('div', { 'data-chart': String(name) }, children);
      component.displayName = String(name);
      charts.set(name, component);
    }
    return charts.get(name);
  } });
  function load(file) {
    if (!compiled.has(file)) {
      const source = readFileSync(new URL(`../src/pages/${file}`, import.meta.url), 'utf8')
        + (file === 'OptionsPage.tsx' ? '\nexport { BrokerBar, Fundamentals, Growth, timestamp };'
          : file === 'OptionsAnalysis.tsx' ? '\nexport { AnalysisHistory, Forecast, TargetRows };' : '');
      compiled.set(file, ts.transpileModule(source, {
        compilerOptions: { module: ts.ModuleKind.CommonJS, jsx: ts.JsxEmit.ReactJSX, target: ts.ScriptTarget.ES2022 },
      }).outputText);
    }
    const sandbox = { exports: {}, Error, URL, URLSearchParams, AbortController, crypto, window,
      requestAnimationFrame: fn => fn(), document: { getElementById: () => null }, ...timers, require: name => {
      if (name === 'react' && hooks) return { ...React, ...hooks };
      if (name === 'lucide-react') return new Proxy({}, { get: () => () => null });
      if (name === 'react-router-dom') return router;
      if (name === 'recharts') return chartModule;
      if (name === '../optionsApi') return api;
      if (name === './optionsFormat' || name === './useOptionsWorkspace') return load(`${name}.ts`);
      if (name === './OptionsGreeks') return load(`${name}.tsx`);
      if (name.startsWith('.')) return { default: function OptionsSectionStub() { return null; } };
      return require(name);
    } };
    vm.runInNewContext(compiled.get(file), sandbox);
    return sandbox.exports;
  }
  return load(analysis ? 'OptionsAnalysis.tsx' : chain ? 'OptionsChain.tsx' : technical ? 'OptionsTechnicals.tsx' : 'OptionsPage.tsx');
}
function elements(node, predicate) {
  if (Array.isArray(node)) return node.flatMap(item => elements(item, predicate));
  if (!node || typeof node !== 'object') return [];
  return [...(predicate(node) ? [node] : []), ...elements(node.props?.children, predicate)];
}
function text(node) {
  if (Array.isArray(node)) return node.map(text).join('');
  return node && typeof node === 'object' ? text(node.props?.children) : node == null || typeof node === 'boolean' ? '' : String(node);
}
function hookRenderer(name, props = {}, { api = {}, search = '', assign = () => {}, technical = false, chain = false, analysis = false, environment = {} } = {}) {
  const slots = [], pending = [], intervals = new Map(), searches = [];
  let cursor = 0, dirty = true, tree, intervalId = 0;
  const hooks = {
    useRef(initial) { const i = cursor++; return slots[i] ||= { current: initial }; },
    useState(initial) {
      const i = cursor++;
      if (!slots[i]) {
        slots[i] = { value: typeof initial === 'function' ? initial() : initial };
        slots[i].set = next => {
          const value = typeof next === 'function' ? next(slots[i].value) : next;
          if (!Object.is(value, slots[i].value)) { slots[i].value = value; dirty = true; }
        };
      }
      return [slots[i].value, slots[i].set];
    },
    useEffect(effect, deps) {
      const i = cursor++;
      if (!slots[i] || deps.some((value, j) => !Object.is(value, slots[i].deps[j]))) {
        const previous = slots[i];
        slots[i] = { deps };
        pending.push(() => { previous?.cleanup?.(); slots[i].cleanup = effect(); });
      }
    },
  };
  const ui = loadDisplay({ hooks, api, technical, chain, analysis,
    router: { NavLink: () => null, useSearchParams: () => [new URLSearchParams(search), value => searches.push(value)] },
    window: { location: { assign } },
    timers: { setInterval: callback => { const id = ++intervalId; intervals.set(id, callback); return id; },
      clearInterval: id => intervals.delete(id), clearTimeout: id => intervals.delete(id),
      setTimeout: callback => { const id = ++intervalId; intervals.set(id, callback); return id; }, ...environment } });
  const render = () => {
    cursor = 0; dirty = false; tree = ui[name](props);
    pending.splice(0).forEach(effect => effect());
    return tree;
  };
  render();
  return {
    ui, render, intervals, searches, get tree() { return tree; },
    get broker() { return elements(tree, item => item.type === ui.BrokerBar)[0]?.props; },
    get fundamentals() { return elements(tree, item => item.type === ui.Fundamentals)[0]?.props; },
    get analysis() { return elements(tree, item => item.props?.run && item.props.current)[0]?.props; },
    async flush() {
      for (let i = 0; i < 15; i++) { await Promise.resolve(); if (dirty) render(); }
      assert.equal(dirty, false);
    },
    dispose() { slots.forEach(slot => slot.cleanup?.()); },
  };
}
const growth = (value = null, comparable = value == null ? 0 : 1, negativeBases = 0) => ({ value, comparable, negativeBases });
function fixture(indexCode = 'NIFTY50', quarterEnd = '2026-09-30') {
  return {
    indexCode, quarterEnd, comparisonQuarterEnd: '2025-09-30', quarters: ['2026-09-30', '2026-06-30'],
    membershipStatus: 'available', membershipAsOf: '2026-12-13', membershipCapturedAt: '2026-12-13T04:30:00Z',
    membershipError: null, membershipSources: ['https://example.test/members'], warnings: [],
    summary: { total: 50, reported: 1, reportedPct: 2, growing: 1, growthUnknown: 49, growingPct: 2,
      sales: growth(18.8), operatingProfit: growth(20.2), pat: growth(21.3), eps: growth(21.5) },
    companies: [
      { isin: 'TEST1', symbol: 'SYNTHETIC', companyName: 'Synthetic Reported Company', status: 'reported',
        reportedAt: '2026-10-30', reportingBasis: 'consolidated', source: 'test',
        sourceUrl: 'https://example.test/result', capturedAt: '2026-12-13T04:30:00Z',
        sales: growth(18.8), operatingProfit: growth(20.2), pat: growth(21.3), eps: growth(21.5),
        marketCap: 123450000000, marketCapAsOf: '2026-12-12T10:00:00Z' },
      { isin: 'TEST2', symbol: null, companyName: 'Synthetic Unreported Company', status: 'not-reported',
        reportedAt: null, reportingBasis: null, source: null, sourceUrl: null, capturedAt: null,
        sales: growth(), operatingProfit: growth(), pat: growth(), eps: growth(), marketCap: null, marketCapAsOf: null },
    ],
  };
}
function pageApi(overrides = {}) {
  const calls = [];
  const api = new Proxy({
    fetchOptionsConnection: async () => { calls.push('connection'); return { configured: true, status: 'disconnected' }; },
    fetchIndexFundamentals: async (index, quarter) => { calls.push(['fundamentals', index, quarter]); return fixture(index, quarter); },
    startOptionsLogin: async () => { calls.push('login'); return { loginUrl: 'https://kite.zerodha.com/connect/login?v=3' }; },
    disconnectOptions: async () => { calls.push('disconnect'); },
    ...overrides,
  }, { get(target, key) {
    if (key in target) return target[key];
    throw new Error(`Unexpected dependency on removed feature: ${String(key)}`);
  } });
  return { api, calls };
}

test('two workspace tabs default to Market Data without restoring old feature requests or making AI calls', async () => {
  const { api, calls } = pageApi();
  const page = hookRenderer('default', {}, { api, search: 'tab=strangle-selling' });
  await page.flush();
  assert.deepEqual(calls, ['connection', ['fundamentals', 'NIFTY50', undefined]]);
  assert.equal(page.fundamentals.data.indexCode, 'NIFTY50');
  const tabs = elements(page.tree, node => node.props?.role === 'tab');
  assert.deepEqual(tabs.map(text), ['Market Data', 'AI Analysis']);
  assert.equal(tabs[0].props['aria-selected'], true);
  assert.doesNotMatch(text(page.tree), /Get Forecast|Strategies|Strangle/);
  tabs[1].props.onClick();
  await page.flush();
  assert.equal(page.analysis.connected, false);
  const { default: Analysis } = loadDisplay({ analysis: true });
  const markup = renderToStaticMarkup(React.createElement(Analysis, page.analysis));
  assert.equal(markup.match(/disabled="">Run AI analysis/g)?.length, 5);
  assert.equal(markup.match(/aria-haspopup="dialog"/g)?.length, 5);
  page.broker.refresh();
  await page.flush();
  assert.deepEqual(calls, ['connection', ['fundamentals', 'NIFTY50', undefined], 'connection']);
  page.dispose();
  assert.equal(page.intervals.size, 0);
});

test('index/quarter selection ignores late responses and does not request forecasts or ingestion', async () => {
  const requests = [];
  const { api } = pageApi({ fetchIndexFundamentals: (index, quarter) => new Promise(resolve => requests.push({ index, quarter, resolve })) });
  const page = hookRenderer('default', {}, { api });
  const select = () => elements(page.tree, node => node.type === 'select');
  select()[0].props.onChange({ target: { value: 'SENSEX' } });
  await page.flush();
  requests[1].resolve(fixture('SENSEX'));
  await page.flush();
  assert.equal(page.fundamentals.data.indexCode, 'SENSEX');
  requests[0].resolve(fixture());
  await page.flush();
  assert.equal(page.fundamentals.data.indexCode, 'SENSEX');
  select()[1].props.onChange({ target: { value: '2026-06-30' } });
  await page.flush();
  assert.equal(requests[2].index, 'SENSEX');
  assert.equal(requests[2].quarter, '2026-06-30');
  assert.equal(page.fundamentals, undefined);
  requests[2].resolve(fixture('SENSEX', '2026-06-30'));
  await page.flush();
  assert.equal(page.fundamentals.data.quarterEnd, '2026-06-30');
  page.dispose();
});

test('fundamentals errors are visible/retryable and broker failures do not hide stored fundamentals', async () => {
  let attempts = 0;
  const { api } = pageApi({
    fetchOptionsConnection: async () => { throw new Error('Connection unavailable'); },
    fetchIndexFundamentals: async () => { if (!attempts++) throw new Error('Publish schema'); return fixture(); },
  });
  const page = hookRenderer('default', {}, { api });
  await page.flush();
  assert.match(text(page.tree), /Publish schema/);
  elements(page.tree, node => node.type === 'button' && text(node) === 'Retry fundamentals')[0].props.onClick();
  await page.flush();
  assert.equal(page.broker.error, 'Connection unavailable');
  assert.ok(page.fundamentals);
  page.dispose();
});

test('summary is initially collapsed and can reveal all constituents including unreported rows', async () => {
  const data = fixture();
  const view = hookRenderer('Fundamentals', { data });
  const button = () => elements(view.tree, node => node.type === 'button' && node.props['aria-controls'])[0];
  const panel = () => elements(view.tree, node => node.props.id === 'options-fundamental-companies')[0];
  assert.equal(button().props['aria-expanded'], false);
  assert.equal(panel().props.hidden, true);
  button().props.onClick();
  await view.flush();
  assert.equal(button().props['aria-expanded'], true);
  assert.equal(panel().props.hidden, false);
  assert.match(text(panel()), /Synthetic Reported Company/);
  assert.match(text(panel()), /Synthetic Unreported Company/);
  assert.match(text(panel()), /Not reported/);
  assert.match(text(panel()), /Unavailable/);
  assert.match(text(view.tree), /Median EPS/);
  assert.match(text(view.tree), /49 unknown/);
  button().props.onClick();
  await view.flush();
  assert.equal(panel().props.hidden, true);
});

test('financial display labels loss bases and coverage, keeps dates honest and rejects unsafe source links', () => {
  const { Fundamentals, Growth, timestamp } = loadDisplay();
  const data = fixture();
  data.companies[0].sourceUrl = 'javascript:alert(1)';
  data.membershipSources.push('http://unsafe.test');
  data.membershipError = 'Membership refresh failed';
  const markup = renderToStaticMarkup(React.createElement(Fundamentals, { data }));
  assert.match(markup, /₹12,345 Cr/);
  assert.match(markup, /2026-10-30 \(source date\)/);
  assert.match(markup, /current minus prior/);
  assert.match(markup, /role="alert"/);
  assert.doesNotMatch(markup, /javascript:|unsafe\.test/);
  const loss = renderToStaticMarkup(React.createElement(Growth, { metric: growth(50, 1, 1), total: 50, aggregate: true }));
  assert.match(loss, /Loss base: 1/);
  assert.match(loss, /1 \/ 50 comparable/);
  assert.match(loss, /\+50%/);
  for (const invalid of ['', '0', '1970-01-01', 'invalid']) assert.equal(timestamp(invalid), 'Unavailable');
});

test('missing membership displays unavailable counts, not a successful zero-company index', () => {
  const { Fundamentals } = loadDisplay();
  const data = fixture();
  data.membershipStatus = 'unavailable';
  data.membershipCapturedAt = null;
  data.membershipSources = [];
  data.companies = [];
  data.warnings = ['Verified membership is unavailable.'];
  data.summary = { total: 0, reported: 0, reportedPct: null, growing: 0, growthUnknown: 0,
    growingPct: null, sales: growth(), operatingProfit: growth(), pat: growth(), eps: growth() };
  const markup = renderToStaticMarkup(React.createElement(Fundamentals, { data }));
  assert.match(markup, /Verified membership is unavailable/);
  assert.doesNotMatch(markup, />0 \/ 0</);
  assert.match(markup, /disabled=""/);
});

test('PAT exposes actual comparison amounts and the nightly check never hides a failed refresh', () => {
  const { Fundamentals } = loadDisplay();
  const data = fixture();
  data.summary.pat = { ...growth(-11.66), currentValue: 255934e7, previousValue: 289723e7 };
  data.refresh = { enabled: true, hourIst: 20, status: 'failed',
    completedAt: '2026-12-14T15:00:00Z', lastSuccessfulAt: '2026-12-11T15:00:00Z' };
  const markup = renderToStaticMarkup(React.createElement(Fundamentals, { data }));
  assert.match(markup, /-11.66%/);
  assert.match(markup, /Current: ₹2,55,934 Cr/);
  assert.match(markup, /Year-ago: ₹2,89,723 Cr/);
  assert.match(markup, /weekdays at 20:00 IST/);
  assert.match(markup, /latest refresh did not complete successfully/);
  assert.match(markup, /not adjusted earnings/);
});

test('broker control states preserve expiry, configuration and callback errors without old forecast copy', () => {
  const { BrokerBar } = loadDisplay();
  const props = { connection: { configured: true, status: 'connected', brokerUserId: 'DEMO', expiresAt: '2026-12-14T00:30:00Z' },
    error: '', callbackStatus: null, busy: false, clock: Date.parse('2026-12-13T10:00:00Z'),
    login() {}, disconnect() {}, refresh() {} };
  const connected = renderToStaticMarkup(React.createElement(BrokerBar, props));
  assert.match(connected, /Connected/);
  assert.match(connected, /Re-login/);
  assert.match(connected, /Disconnect Zerodha/);
  const expired = renderToStaticMarkup(React.createElement(BrokerBar, { ...props, clock: Date.parse('2026-12-15T00:00:00Z') }));
  assert.match(expired, /Session expired/);
  assert.doesNotMatch(expired, /Disconnect Zerodha/);
  const unconfigured = renderToStaticMarkup(React.createElement(BrokerBar, {
    ...props, connection: { configured: false, status: 'disconnected' }, callbackStatus: 'error',
  }));
  assert.match(unconfigured, /Broker setup required/);
  assert.match(unconfigured, /Broker login failed/);
  assert.doesNotMatch(unconfigured, /forecast|saved data/i);
});

test('login accepts only the existing official HTTPS broker host and failures remain visible', async () => {
  for (const loginUrl of ['http://kite.zerodha.com/connect/login', 'https://kite.zerodha.com.attacker.test',
    'https://user:pass@kite.zerodha.com/connect/login', 'javascript:alert(1)', 'https://kite.zerodha.com/connect/login?v=3']) {
    const assigned = [];
    const { api } = pageApi({ startOptionsLogin: async () => ({ loginUrl }) });
    const page = hookRenderer('default', {}, { api, assign: value => assigned.push(value) });
    await page.flush();
    await page.broker.login();
    await page.flush();
    if (loginUrl === 'https://kite.zerodha.com/connect/login?v=3') assert.deepEqual(assigned, [loginUrl]);
    else { assert.equal(assigned.length, 0); assert.match(page.broker.error, /official HTTPS Zerodha/); }
    page.dispose();
  }
});

test('disconnect refreshes broker state only and callback refresh removes feedback without navigating tabs', async () => {
  const { api, calls } = pageApi();
  const page = hookRenderer('default', {}, { api, search: 'connection=connected' });
  await page.flush();
  await page.broker.disconnect();
  await page.flush();
  assert.deepEqual(calls, ['connection', ['fundamentals', 'NIFTY50', undefined], 'disconnect', 'connection']);
  page.broker.refresh();
  await page.flush();
  assert.equal(page.searches[0].has('connection'), false);
  assert.equal(page.searches[0].has('tab'), false);
  page.dispose();
});

function peFixture(indexCode = 'NIFTY50') {
  return {
    indexCode, range: 'all', from: '2024-12-13', to: '2026-12-13', latestPe: indexCode === 'SENSEX' ? 21.51 : 21.11,
    latestClose: indexCode === 'SENSEX' ? 84605.19 : 25921.8, knownAt: '2026-12-13T04:30:00Z',
    asOf: '2026-12-11', capturedAt: '2026-12-13T04:30:00Z', sourceUrl: 'https://example.test/official.csv',
    status: 'ready', lastCheckedAt: '2026-12-13T04:30:00Z', lastError: null, historyFrom: '2025-12-15',
    points: [{ date: '2024-12-09', pe: 21, unavailableReason: null, close: null,
      capturedAt: '2026-12-12T04:30:00Z', sourceUrl: 'https://example.test/legacy.csv' },
      { date: '2026-12-10', pe: null, unavailableReason: 'Publisher unavailable', close: 25000,
        capturedAt: '2026-12-13T04:30:00Z', sourceUrl: 'https://example.test/na.csv' },
      { date: '2026-12-11', pe: indexCode === 'SENSEX' ? 21.51 : 21.11, unavailableReason: null,
        close: indexCode === 'SENSEX' ? 84605.19 : 25921.8,
        capturedAt: '2026-12-13T04:30:00Z', sourceUrl: 'https://example.test/latest.csv' }], warnings: [],
  };
}

test('paired chart shows all history without period buttons and uses separate labelled axes with truthful gaps', async () => {
  const calls = [];
  const page = hookRenderer('default', { indexCode: 'NIFTY50' }, {
    technical: true, api: { fetchIndexTechnicals: async (...args) => { calls.push(args); return peFixture(); } },
  });
  await page.flush();
  assert.deepEqual(calls, [['NIFTY50']]);
  const selected = elements(page.tree, node => node.type === 'button' && node.props['aria-pressed']);
  assert.equal(selected.length, 0);
  const markup = renderToStaticMarkup(page.tree);
  assert.match(markup, /21.11x/);
  assert.doesNotMatch(markup, /21.11%/);
  assert.match(markup, /11 Dec 2026/);
  assert.match(markup, /Official source/);
  assert.match(markup, /Publisher unavailable/);
  assert.match(markup, /25,921.8 pts/);
  assert.match(markup, /Captured at/);
  assert.match(markup, /Later backfills were not known/);
  const chart = elements(page.tree, node => node.type?.displayName === 'LineChart')[0];
  assert.equal(chart.props.data.length, 3);
  assert.equal(chart.props.data[1].pe, null);
  assert.equal(chart.props.data[0].close, null);
  assert.equal(chart.props.data[0].date, '2024-12-09');
  const lines = elements(page.tree, node => node.type?.displayName === 'Line');
  assert.deepEqual(lines.map(line => line.props.dataKey), ['pe', 'close']);
  assert.ok(lines.every(line => line.props.connectNulls === false && line.props.type === 'linear'));
  const axes = elements(page.tree, node => node.type?.displayName === 'YAxis');
  assert.deepEqual(axes.map(axis => axis.props.yAxisId), ['pe', 'close']);
  assert.equal(axes[1].props.orientation, 'right');
  assert.match(markup, /Left: P\/E \(x\)/);
  assert.match(markup, /Right: close \(pts\)/);
  page.dispose();
});

test('paired history rejects late previous-index results without separate chart-period state', async () => {
  const requests = [], props = { indexCode: 'NIFTY50' };
  const page = hookRenderer('default', props, { technical: true, api: {
    fetchIndexTechnicals: index => new Promise(resolve => requests.push({ index, resolve })),
  } });
  props.indexCode = 'SENSEX';
  page.render();
  await page.flush();
  assert.deepEqual(requests.map(({ index }) => index), ['NIFTY50', 'SENSEX']);
  requests[1].resolve(peFixture('SENSEX'));
  await page.flush();
  requests[0].resolve(peFixture());
  await page.flush();
  assert.match(text(page.tree), /21.51x/);
  assert.doesNotMatch(text(page.tree), /21.11x/);
  page.dispose();
});

test('P/E API failures are explicit and retryable; source failures retain dated earlier observations', async () => {
  let attempts = 0;
  const data = peFixture();
  data.status = 'refresh-failed';
  data.lastError = 'Official source timed out';
  data.warnings = ['Earlier observations retained'];
  data.sourceUrl = 'javascript:alert(1)';
  const page = hookRenderer('default', { indexCode: 'NIFTY50' }, { technical: true, api: {
    fetchIndexTechnicals: async () => { if (!attempts++) throw new Error('Database unavailable'); return data; },
  } });
  await page.flush();
  assert.match(text(page.tree), /Database unavailable/);
  elements(page.tree, node => node.type === 'button' && text(node) === 'Retry P\/E history')[0].props.onClick();
  await page.flush();
  const markup = renderToStaticMarkup(page.tree);
  assert.match(markup, /21.11x/);
  assert.match(markup, /Official source timed out/);
  assert.match(markup, /Earlier observations retained/);
  assert.doesNotMatch(markup, /javascript:/);
  page.dispose();
});

test('P/E unavailable values are not zero or replaced by an older/current-other-index quote', async () => {
  const data = peFixture('SENSEX');
  data.latestPe = null;
  data.latestClose = null;
  data.status = 'unavailable';
  data.points = [{ date: '2026-12-11', pe: null, unavailableReason: 'Not meaningful', close: null,
    capturedAt: '2026-12-13T04:30:00Z', sourceUrl: 'https://example.test/na.csv' }];
  const page = hookRenderer('default', { indexCode: 'SENSEX' }, {
    technical: true, api: { fetchIndexTechnicals: async () => data },
  });
  await page.flush();
  assert.match(text(page.tree), /Unavailable/);
  assert.match(text(page.tree), /No published P\/E or index closing levels/);
  assert.doesNotMatch(text(page.tree), /0x|21.11x/);
  assert.equal(elements(page.tree, node => node.type?.displayName === 'LineChart').length, 0);
  page.dispose();
});

const connection = { status: 'connected', configured: true, brokerUserId: 'TEST',
  loginAt: '2026-12-14T03:00:00Z', expiresAt: '2099-12-15T00:00:00Z' };
const capture = (spot, cutoff = '2026-12-14T05:00:00Z', expiry = '2026-12-15') => ({
  cutoff, levels: { spot, spotObservedAt: cutoff, basis: 'live', charts: [], expiries: [], warnings: [] },
  slots: [{ id: 'W1', expiry, sessions: 2, fundamentalPct: 5, overlap: 'M1' }], derivatives: [],
});
const prediction = (source = 'ai', slot = 'W1') => ({
  indexCode: 'NIFTY50', slot, source, expiry: '2026-12-15', asOf: '2026-12-14T05:00:00Z',
  generatedAt: '2026-12-14T05:00:10Z', fundamentalPct: 5, effectiveFundamentalPct: 4,
  outlooks: [
    { role: 'day', label: 'Today', targetAt: '2026-12-14T10:00:00Z', direction: 'Bullish',
      travel: { low: 24900, high: 25250 }, close: { low: 25000, high: 25100 }, samples: 50 },
    { role: 'expiry', label: 'Expiry', targetAt: '2026-12-15T10:00:00Z', direction: 'Neutral',
      travel: { low: 24800, high: 25450 }, close: { low: 24980, high: 25050 }, samples: 200 },
  ],
  referenceLimitation: 'No liquid hedge', reasons: ['Test evidence'], limitations: ['Sparse observations'],
});
const byText = (tree, label) => elements(tree, node => node.type === 'button' && text(node).trim() === label)[0].props;
const tab = async (page, label) => { byText(page.tree, label).onClick(); await page.flush(); };
const renderAnalysis = page => renderToStaticMarkup(React.createElement(loadDisplay({ analysis: true }).default, page.analysis));

test('View Technicals opens the latest analysis capture without another broker request and distinguishes previous data', async () => {
  const market = capture(25123, '2026-12-16T19:20:00Z');
  Object.assign(market.levels, { basis: 'last-session', fromDailyClose: true, spotObservedAt: '2026-12-16T10:00:00Z' });
  market.statistics = { atr14: 225 };
  let calls = 0;
  const { api } = pageApi({ fetchOptionsConnection: async () => connection, runIndexAnalysis: async () => {
    if (++calls > 1) throw new Error('No verified daily candle');
    return { market, prediction: prediction('calculated'), error: 'Foundry unavailable' };
  } });
  const page = hookRenderer('default', {}, { api });
  await page.flush();
  assert.match(text(page.tree), /TechnicalsRefresh levels & market data or run an analysis/);
  await tab(page, 'AI Analysis');
  await page.analysis.run('W1');
  await page.flush();
  assert.match(text(page.tree), /Daily close 25,123/);
  await tab(page, 'View Technicals');
  assert.equal(elements(page.tree, el => el.props?.id === 'panel-market')[0].props.hidden, false);
  assert.match(text(page.tree), /Latest Zerodha calculations/);
  const chain = elements(page.tree, el => el.props?.result?.market)[0];
  const chainHtml = renderToStaticMarkup(React.createElement(loadDisplay({ chain: true }).default, chain.props));
  assert.match(chainHtml, /225 pts/);
  assert.equal(calls, 1);
  await tab(page, 'AI Analysis');
  await page.analysis.run('W1');
  await page.flush();
  assert.match(renderAnalysis(page), /No verified daily candle/);
  assert.doesNotMatch(text(page.tree), /Market data not updated/);
  await tab(page, 'View Technicals');
  const previous = elements(page.tree, el => el.type === 'details' && text(el).includes('Previous Zerodha calculations'));
  assert.equal(previous.length, 1);
  assert.ok(!previous[0].props.open);
  assert.equal(calls, 2);
  page.dispose();
});

test('explicit refresh failures retain dated results on both tabs and index switches, not across login changes', async () => {
  let broker = connection;
  const calls = [];
  const { api } = pageApi({
    fetchOptionsConnection: async () => broker,
    refreshOptionChain: async indexCode => {
      calls.push(indexCode);
      if (calls.length === 2) throw new Error('Zerodha unavailable');
      return { status: 'completed', indexCode, market: capture(indexCode === 'NIFTY50' ? 25001 : 84001) };
    },
  });
  const page = hookRenderer('default', {}, { api });
  const select = async value => {
    elements(page.tree, node => node.type === 'select')[0].props.onChange({ target: { value } });
    await page.flush();
  };
  const refresh = async () => { await byText(page.tree, 'Refresh levels & market data').onClick(); await page.flush(); };
  await page.flush();
  assert.deepEqual(calls, []);
  await refresh();
  await refresh();
  assert.match(text(page.tree), /Last successful market data: 14 Dec 2026/);
  assert.match(text(page.tree), /Zerodha unavailable/);
  assert.match(text(page.tree), /Spot 25,001/);
  await select('SENSEX');
  assert.doesNotMatch(text(page.tree), /25,001/);
  await refresh();
  await tab(page, 'AI Analysis');
  assert.match(text(page.tree), /Spot 84,001/);
  await select('NIFTY50');
  assert.match(text(page.tree), /Spot 25,001/);
  assert.deepEqual(calls, ['NIFTY50', 'NIFTY50', 'SENSEX']);
  page.broker.refresh();
  await page.flush();
  assert.ok(page.analysis.current.result);
  broker = { ...connection, loginAt: '2026-12-14T03:05:00Z' };
  page.broker.refresh();
  await page.flush();
  assert.equal(page.analysis.current.result, undefined);
  await select('SENSEX');
  assert.equal(page.analysis.current.result, undefined);
  page.dispose();
});

test('only clicked slots run, duplicate clicks are ignored and late captures cannot replace newer market data', async () => {
  const requests = [];
  const { api } = pageApi({ fetchOptionsConnection: async () => connection,
    runIndexAnalysis: (...args) => new Promise(resolve => requests.push({ args, resolve })) });
  const page = hookRenderer('default', {}, { api });
  await page.flush();
  await tab(page, 'AI Analysis');
  const cards = () => elements(loadDisplay({ analysis: true }).default(page.analysis), node => node.type === 'article');
  const run = i => byText(cards()[i], 'Run AI analysis').onClick();
  run(0); run(0); run(2);
  await page.flush();
  assert.deepEqual(requests.map(x => x.args.slice(0, 2)), [['NIFTY50', 'W1'], ['NIFTY50', 'M1']]);
  assert.notEqual(requests[0].args[2], requests[1].args[2]);
  assert.equal(requests[0].args[3], undefined);
  assert.equal(page.analysis.current.runs.W1.pending, true);
  requests[1].resolve({ market: capture(25003, '2026-12-14T05:01:00Z'), prediction: prediction('ai', 'M1') });
  await page.flush();
  requests[0].resolve({ market: capture(25002), prediction: prediction() });
  await page.flush();
  assert.match(text(page.tree), /Spot 25,003/);
  assert.ok(page.analysis.current.runs.W1.ai);
  assert.ok(page.analysis.current.runs.M1.ai);
  assert.match(renderAnalysis(page), /Shared expiry with M1/);
  run(0);
  await page.flush();
  assert.equal(requests[2].args[3], '2026-12-15');
  requests[2].resolve({ market: capture(25004, '2026-12-14T05:02:00Z', '2026-12-22'),
    prediction: prediction('calculated'), error: 'Foundry unavailable' });
  await page.flush();
  const html = renderAnalysis(page);
  assert.match(html, /Calculated - non-AI/);
  assert.match(html, /Earlier successful AI prediction/);
  assert.match(html, /Foundry unavailable/);
  assert.match(html, /Rolled from 15 Dec 2026 to 22 Dec 2026/);
  await tab(page, 'Market Data');
  assert.match(text(page.tree), /Spot 25,004/);
  await tab(page, 'AI Analysis');
  run(0);
  await page.flush();
  await page.broker.disconnect();
  await page.flush();
  assert.equal(requests[3].args[4].aborted, true);
  requests[3].resolve({ market: capture(25005), prediction: prediction() });
  await page.flush();
  assert.equal(page.analysis.current.result, undefined);
  assert.equal(page.analysis.current.runs, undefined);
  page.dispose();
});

test('forecasts render two distinct travel and close bands, or only the combined next-session expiry', () => {
  const { Forecast } = loadDisplay({ analysis: true });
  const output = prediction();
  const render = () => renderToStaticMarkup(React.createElement(Forecast, { output }));
  const separate = render();
  assert.equal(separate.match(/class="options-comparison"/g)?.length, 2);
  assert.match(separate, /Today .*14 Dec 2026.*24,900 – 25,250.*25,000 – 25,100.*Bullish/);
  assert.match(separate, /Expiry .*15 Dec 2026.*24,800 – 25,450.*24,980 – 25,050.*Neutral/);
  assert.match(separate, /No liquid hedge/);
  output.outlooks = [{ ...output.outlooks[1], role: 'day-expiry', label: 'Next session / Expiry' }];
  const merged = render();
  assert.equal(merged.match(/class="options-comparison"/g)?.length, 1);
  assert.match(merged, /Next session \/ Expiry.*15 Dec 2026/);
  assert.doesNotMatch(merged, /Bullish|no.trade|verdict/i);
  output.outlooks = [prediction().outlooks[0]];
  output.source = 'calculated';
  output.expiry = null;
  const partial = render();
  assert.equal(partial.match(/class="options-comparison"/g)?.length, 1);
  assert.match(partial, /Calculated - non-AI/);
  assert.match(partial, /Expiry Unavailable/);
  assert.doesNotMatch(partial, /Neutral/);
});

test('expiry day shows one shared futures stop row with both sides, no strike form or carry', () => {
  const output = prediction();
  output.outlooks = [{ ...output.outlooks[1], role: 'day-expiry', label: 'Today / Expiry',
    travel: { low: 25685.15, high: 26229.71 } }];
  const intradayExitBy = '2026-12-15T15:15:00+05:30';
  const intraday = { symbol: 'NFO:NIFTY26DECFUT', expiry: '2026-12-29', lower: 25810, upper: 26020,
    candleMinutes: 5, exitBy: intradayExitBy };
  const plan = { intraday, intradayExitBy, carryExitBy: null, carry: null, planningOnly: true };
  const { Forecast } = loadDisplay({ analysis: true });
  const html = renderToStaticMarkup(React.createElement(Forecast, {
    output: { ...output, calculatedOutlooks: output.outlooks, manualExits: plan },
  }));
  assert.equal(html.match(/<tfoot>/g)?.length, 1);
  assert.match(html, /Direction.*<tfoot>.*Intraday SL.*5m close.*colSpan="2".*PE ≤ 25,810.*CE ≥ 26,020.*NFO:NIFTY26DECFUT.*15:15 IST.*Planning only.*<\/table>/i);
  assert.doesNotMatch(html, /<input|<select|Weekly SL|Carry SL|Single short option exit/);
});

test('missing futures evidence leaves time exits visible without manufacturing a price from the forecast', () => {
  const { Forecast } = loadDisplay({ analysis: true });
  const output = { ...prediction('calculated'), manualExits: { intraday: null, carry: null, planningOnly: false,
    intradayExitBy: '2026-12-14T15:15:00+05:30', carryExitBy: '2026-12-15T15:15:00+05:30',
    limitation: 'No verified price for a same-index future.' } };
  const html = renderToStaticMarkup(React.createElement(Forecast, { output, historical: true }));
  assert.match(html, /Intraday SL.*Unavailable.*15:15 IST.*Historical.*Weekly SL.*Unavailable.*15:15 IST.*No verified price/);
  assert.doesNotMatch(html, /≤|≥/);
});

test('hedged references distinguish gross planning, dated futures exits and expired capture-only metrics', () => {
  const { Forecast } = loadDisplay({ analysis: true });
  const output = prediction();
  const intraday = { symbol: 'NIFTYTESTFUT', expiry: '2026-12-29', lower: 24990, upper: 25110,
    candleMinutes: 5, exitBy: '2026-12-14T09:45:00Z' };
  const legs = [25600, 24600, 25700, 24500].map((strike, i) => ({
    action: i < 2 ? 'Short' : 'Long', type: i % 2 ? 'PE' : 'CE', strike, symbol: `TEST${strike}`,
  }));
  output.referenceLimitation = null;
  output.asOf = '2020-01-01T05:00:00Z';
  output.reference = { legs, lotSize: 50, grossCredit: 1000, grossMaxLoss: 4000, estimatedCosts: null,
    lowerBreakeven: 24580, upperBreakeven: 25620, planningOnly: true, intraday,
    carry: { ...intraday, lower: 24800, upper: 25300, candleMinutes: 15, exitBy: '2026-12-15T09:45:00Z' } };
  const greeks = { delta: 0.15, gamma: 0.0001, theta: -1, vega: 3, rho: 0.5 };
  const analytics = { legs: legs.map(() => ({ greeks, premium: 10, ivPct: 16 })), netGreeks: greeks };
  const render = historical => renderToStaticMarkup(React.createElement(Forecast, { output, analytics, historical }));
  const planning = render(false);
  assert.match(planning, /Planning only.*Gross max loss ₹4,000 \/ lot/);
  assert.match(planning, /Short CE.*Short PE.*Long CE.*Long PE/);
  const tables = planning.match(/<table.*?<\/table>/g);
  assert.match(tables[0], /Intraday SL.*5m close.*PE ≤ 24,990.*CE ≥ 25,110.*NIFTYTESTFUT/);
  assert.match(tables[1], /Weekly SL.*15m close.*PE ≤ 24,800.*CE ≥ 25,300.*NIFTYTESTFUT/);
  assert.doesNotMatch(tables[0], /Weekly SL/);
  assert.doesNotMatch(tables[1], /Intraday SL/);
  assert.match(planning, /Net risk unavailable/);
  assert.match(planning, /Signed net \/ lot/);
  assert.doesNotMatch(render(true), /Leg Greeks|Signed net/);
  Object.assign(output.reference, { planningOnly: false, estimatedCosts: 0, netCredit: 1000, netMaxLoss: 4000, carry: null });
  assert.match(render(false), /Historical only · over 60s old.*Net max loss ₹4,000/);
  assert.doesNotMatch(render(false), /Weekly SL|Unknown/);
});

test('AI and calculated bands are paired by role and date, including a combined expiry', () => {
  const { Forecast } = loadDisplay({ analysis: true });
  const output = prediction();
  output.calculatedOutlooks = output.outlooks.map(target => ({
    ...target, travel: { low: target.role === 'day' ? 24833 : 24725, high: 25600 },
    close: { low: 24875, high: 25060 }, direction: 'Bearish',
  })).reverse();
  const render = () => renderToStaticMarkup(React.createElement(Forecast, { output }));
  const html = render();
  assert.equal(html.match(/class="options-comparison"/g)?.length, 2);
  assert.match(html, /Today.*AI forecast.*Calculated.*24,900 – 25,250.*24,833 – 25,600.*Bullish.*Bearish/);
  assert.match(html, /Expiry · .*24,800 – 25,450.*24,725 – 25,600.*Neutral.*Bearish/);
  assert.match(html, /Foundry did not see the calculated forecast/);
  output.outlooks = [{ ...output.outlooks[1], role: 'day-expiry', label: 'Today / Expiry' }];
  output.calculatedOutlooks = [{ ...output.calculatedOutlooks[0], role: 'day-expiry', label: 'Today / Expiry' }];
  const merged = render();
  assert.equal(merged.match(/class="options-comparison"/g)?.length, 1);
  assert.match(merged, /Today \/ Expiry.*Neutral.*Bearish/);
});

test('history shows both forecasts for new successes and does not invent a baseline for legacy runs', async () => {
  const calls = [];
  const items = [{ ...prediction(), calculatedOutlooks: prediction().outlooks },
    { ...prediction(), expiry: '2026-12-08', generatedAt: '2026-12-04T05:00:00Z' },
    prediction('calculated'), prediction('ai', 'W2')];
  const view = hookRenderer('AnalysisHistory', { indexCode: 'NIFTY50', slot: 'W1' }, { analysis: true,
    api: { fetchAnalysisHistory: async (...args) => { calls.push(args); return { items }; } } });
  assert.equal(calls.length, 0);
  await byText(view.tree, 'History').onClick();
  await view.flush();
  assert.deepEqual(calls.map(args => args.slice(0, 2)), [['NIFTY50', 'W1']]);
  const html = renderToStaticMarkup(view.tree);
  assert.equal(html.match(/class="options-comparison"/g)?.length, 4);
  assert.match(html, /AI vs calculated.*AI-selected scenario \(legacy\)/);
  assert.match(html, /Expiry 15 Dec 2026.*Expiry 8 Dec 2026/);
  assert.doesNotMatch(html, /Calculated - non-AI|Greek/);
  view.dispose();
});

function spreadPrediction() {
  const output = prediction();
  output.calculatedOutlooks = output.outlooks;
  output.pricingSource = 'Fixture rate and yield';
  output.pricingAsOf = '2026-12-11';
  const pair = { shortSymbol: 'FIX24700PE', sell: 24700, hedgeSymbol: 'FIX24600PE', buy: 24600,
    lotSize: 50, netCredit: 1330, reward: 875, stressedLoss: 700, rewardRisk: 1.25, maxLoss: 3810,
    estimatedCosts: 140, method: 'stress-v1' };
  const carry = { role: 'expiry', symbol: 'FIXDECFUT', futureExpiry: '2026-12-29', candleMinutes: 15,
    exitBy: '2026-12-15T09:45:00Z', validUntil: '2026-12-14T05:00:30Z',
    put: { basis: 'future', level: 24790.75, status: 'confirmed', code: 'swing', spread: { side: 'PE', pair } },
    call: { basis: 'future', level: 25320, status: 'breached', code: 'adverse-close', reason: 'Closed above trigger.',
      spread: { side: 'CE', reason: 'Carry stop breached.' } } };
  const day = { ...carry, role: 'day', candleMinutes: 5, exitBy: '2026-12-14T09:45:00Z',
    put: { basis: 'future', level: 24990, status: 'provisional', code: 'opening', reason: 'Wait for four bars.',
      spread: { side: 'PE', reason: 'Opening stop not confirmed.' } },
    call: { basis: 'spot', level: 25250, status: 'missing', code: 'bars-missing', reason: 'No consecutive bars.',
      spread: { side: 'CE', reason: 'No verified futures level.' } } };
  output.stops = [carry, day];
  return output;
}

test('the same saved output keeps opening, spot and independent carry results on narrow and wide screens', async () => {
  const output = spreadPrediction();
  const calls = [];
  const api = { fetchAnalysisHistory: async (index, slot) => { calls.push([index, slot]); return { items: [output] }; } };
  async function history(innerWidth) {
    const page = hookRenderer('AnalysisHistory', { indexCode: 'NIFTY50', slot: 'W1' }, {
      api, analysis: true, environment: { window: { innerWidth } },
    });
    await byText(page.tree, 'History').onClick();
    await page.flush();
    const html = renderToStaticMarkup(page.tree);
    page.dispose();
    return html;
  }
  const html = await history(360);
  assert.equal(html, await history(1366));
  assert.deepEqual(calls, [['NIFTY50', 'W1'], ['NIFTY50', 'W1']]);
  const [day, carry] = html.match(/<table.*?<\/table>/g);
  assert.match(day, /Intraday.*5m close.*PE ≤ 24,990.*Provisional opening.*Wait for four bars/);
  assert.match(day, /CE ≥ 25,250 · Spot invalidation only.*No consecutive bars.*15:15 IST.*Historical only/);
  assert.match(day, /Opening stop not confirmed.*No verified futures level.*bars-missing/);
  assert.doesNotMatch(day, /Sell|Buy hedge|24,790/);
  assert.match(carry, /Weekly carry.*15m close.*24,790.75.*25,320.*Breached.*FIXDECFUT.*29 Dec 2026/);
  assert.match(carry, /PE spread.*INR \/ lot.*Historical only.*Sell.*24,700.*Buy hedge.*24,600.*₹1,330.*₹700.*1.25:1/);
  assert.match(carry, /FIX24700PE.*FIX24600PE.*50 units.*₹875.*₹140.*₹3,810.*stress-v1.*CE spread.*Carry stop breached/);
  assert.match(html, /Fixture rate and yield.*11 Dec 2026/);
  assert.doesNotMatch(html, /Hedged reference|Snapshot until|No liquid hedge|<input|<select/);
});

test('a merged expiry has no carry, and neither planning nor a spot boundary can supply a pair', () => {
  const output = spreadPrediction();
  const [carry, day] = output.stops;
  day.role = 'day-expiry';
  output.outlooks = output.calculatedOutlooks = [{ ...output.outlooks[0], role: day.role }];
  day.put = { ...carry.put, status: 'planning', reason: 'Previous session only.' };
  day.call.spread = { ...carry.put.spread, side: 'CE' };
  const { Forecast } = loadDisplay({ analysis: true });
  const html = renderToStaticMarkup(React.createElement(Forecast, { output, historical: true }));
  assert.equal(html.match(/class="options-spread-row"/g)?.length, 2);
  assert.match(html, /Planning only.*Previous session only.*Spot invalidation only/);
  assert.doesNotMatch(html, /FIX24700PE|carry|₹/);
});

test('monthly CE survives a PE conflict; calculated fallback keeps reasons and opening risk without a spread', () => {
  const output = spreadPrediction();
  output.slot = 'M2';
  const [carry] = output.stops;
  carry.call = { ...carry.put, level: 25500, spread: { side: 'CE', pair: { ...carry.put.spread.pair,
    shortSymbol: 'FIX25600CE', sell: 25600, hedgeSymbol: 'FIX25700CE', buy: 25700 } } };
  carry.put = { ...carry.put, status: 'conflict', reason: 'Carry not wider.', spread: { side: 'PE', reason: 'Carry not wider.' } };
  const { Forecast } = loadDisplay({ analysis: true });
  const render = () => renderToStaticMarkup(React.createElement(Forecast, { output, historical: true }));
  const html = render();
  assert.match(html, /Monthly carry.*Conflict.*PE spread.*Carry not wider.*CE spread.*25,600.*25,700.*FIX25600CE/);
  assert.doesNotMatch(html, /FIX24700PE/);
  output.source = 'calculated';
  output.calculatedOutlooks = null;
  output.limitations = ['Provisional opening outlook: fewer than four completed 5-minute index candles.'];
  carry.call.spread = { side: 'CE', reason: 'Both forecasts required.' };
  const fallback = render();
  assert.match(fallback, /Calculated - non-AI.*Provisional opening outlook.*<table.*Monthly carry.*Both forecasts required/);
  assert.doesNotMatch(fallback, /₹|Hedged reference|AI forecast/);
});

test('snapshot age uses server time, survives tab remounts and sleep, and never refreshes or re-dates a replay', async () => {
  const output = spreadPrediction();
  const receipt = { serverDate: Date.parse('2026-12-14T05:00:20Z'), wallTime: Date.parse('2040-01-01'), monotonicTime: 1000 };
  let wall = receipt.wallTime, mono = receipt.monotonicTime;
  const environment = { Date: class extends Date { static now() { return wall; } }, performance: { now: () => mono },
    window: new EventTarget(), document: new EventTarget() };
  let requests = 0;
  const { api } = pageApi({ fetchOptionsConnection: async () => connection, runIndexAnalysis: async () => {
    requests++;
    return { market: capture(25000), prediction: output, receipt };
  } });
  const page = hookRenderer('default', {}, { api });
  await page.flush();
  await tab(page, 'AI Analysis');
  await page.analysis.run('W1');
  await page.flush();
  const render = () => renderToStaticMarkup(React.createElement(loadDisplay({ analysis: true, timers: environment }).default, page.analysis));
  const fresh = render();
  assert.match(fresh, /Snapshot until.*10:30:30.*IST/);
  assert.doesNotMatch(fresh, /Stale · historical only/);
  const view = hookRenderer('TargetRows', { ...page.analysis.current.runs.W1.ai, columns: 2, stops: output.stops[0] },
    { analysis: true, environment });
  assert.equal(view.intervals.size, 1);
  wall += 10000;
  environment.document.dispatchEvent(new Event('visibilitychange'));
  await view.flush();
  assert.match(text(view.tree), /Stale · historical only/);
  assert.equal(view.intervals.size, 0);
  view.dispose();
  await tab(page, 'Market Data');
  mono += 10000;
  wall -= 20000;
  await tab(page, 'AI Analysis');
  assert.match(render(), /Stale · historical only.*FIX24700PE/);
  assert.equal(requests, 1);
  mono = receipt.monotonicTime;
  const replay = { ...page.analysis, current: { runs: { W1: { ...page.analysis.current.runs.W1, replayed: true } } } };
  const html = renderToStaticMarkup(React.createElement(loadDisplay({ analysis: true, timers: environment }).default, replay));
  assert.match(html, /Previously completed request.*Historical only.*FIX24700PE/);
  assert.doesNotMatch(html, /Snapshot until/);
  page.dispose();
});

test('OI levels and peaks change with expiry independently of 5m, 1D and 1W chart levels', async () => {
  const expiry = { nearest: true, monthly: true, expiry: '2026-12-29', support: 24900, resistance: 25200,
    highestCallOi: { strike: 24950, openInterest: 85000 }, highestPutOi: { strike: 25100, openInterest: 99000 } };
  const result = { indexCode: 'NIFTY50',
    levels: { spot: 25003, spotObservedAt: '2026-12-14T09:00:00Z', basis: 'live', warnings: [],
      charts: [{ timeframe: '5m', support: null, resistance: null }, { timeframe: '1D', support: 24901, resistance: 25100 },
        { timeframe: '1W', support: 24000, resistance: 26000 }],
      expiries: [expiry, { ...expiry, expiry: '2027-01-26', nearest: false, support: 24500, resistance: null }] } };
  const view = hookRenderer('default', { result }, { chain: true });
  const values = () => elements(view.tree, node => node.type === 'dd').map(text);
  const charts = () => elements(view.tree, node => node.type === 'tbody')[0];
  assert.deepEqual(values(), ['24,900', '25,200', '99,000', '85,000']);
  assert.match(text(view.tree), /Spot 25,003/);
  assert.match(text(view.tree), /Strike 24,950/);
  assert.match(text(view.tree), /Strike 25,100/);
  const original = text(charts());
  assert.match(original, /5 minutes——/);
  assert.match(original, /1 day24,90125,100/);
  assert.match(original, /1 week24,00026,000/);
  elements(view.tree, node => node.type === 'select')[0].props.onChange({ target: { value: '2027-01-26' } });
  await view.flush();
  assert.deepEqual(values(), ['24,500', '—', '99,000', '85,000']);
  assert.equal(text(charts()), original);
  view.dispose();
});

test('market-only response selects available derivative dates with absent OI and preserves percentage and Greek units', () => {
  const market = capture(25000);
  market.statistics = { atr14: 245, intradayChangePct: 0, gapPct: -0.2 };
  market.derivatives = [{ expiry: '2026-12-15', atmStrike: 25000, atmIvPct: 12.5, impliedMove: 105,
    impliedMovePct: 0.42, call: { premium: 65, ivPct: 12, greeks: { delta: 0.41, gamma: 0.0000321 } },
    put: null, futureSymbol: 'TESTFUT', futureExpiry: '2026-12-29', futurePrice: 25014, basisPoints: 14,
    priceBasis: 'European mid', limitation: 'No usable put' }];
  const { default: Chain } = loadDisplay({ chain: true });
  const html = renderToStaticMarkup(React.createElement(Chain, { result: { indexCode: 'NIFTY50', market, levels: null } }));
  assert.match(html, /12.5%.*105 pts · 0.42%/);
  assert.match(html, /TESTFUT · 29 Dec 2026 · 25,014 pts/);
  assert.match(html, /No usable put.*0.41.*0.0000321/);
  assert.match(html, /Intraday change.*0%/);
  assert.doesNotMatch(html, /undefined|NaN/);
});

test('market inputs show annualised India VIX, dated MCX contract and same-instrument percentage changes', () => {
  const { default: ChainData } = loadDisplay({ chain: true });
  const quote = { observedAt: '2026-12-16T10:00:00Z', delayed: true, lastPrice: 15.75, changePct: 5,
    previousClose: 15, open: 15.1, high: 16, low: 14.9, instrument: 'NSE:INDIA VIX', expiry: null };
  const result = { indexCode: 'SENSEX', levels: {
    spot: 84000, basis: 'last-session', spotObservedAt: quote.observedAt, warnings: [], charts: [], expiries: [],
    indiaVix: quote, crudeOil: { instrument: 'MCX:CRUDEOIL27JANFUT', expiry: '2027-01-18', observedAt: '2026-12-16T15:00:00Z',
      delayed: false, lastPrice: 6272, changePct: -2, previousClose: 6400, open: 6390, low: 6200, high: 6400 },
  } };
  const render = () => renderToStaticMarkup(React.createElement(ChainData, { result }));
  const html = render();
  assert.match(html, /15.75%/);
  assert.match(html, /\+5% vs previous close/);
  assert.match(html, /NIFTY-derived/);
  assert.match(html, /Dated reference/);
  assert.match(html, /₹6,272 \/ barrel/);
  assert.match(html, /-2% vs previous close/);
  assert.match(html, /MCX:CRUDEOIL27JANFUT · Expires 18 Jan 2027/);
  assert.match(html, /₹6,200/);
  result.levels.crudeOil = null;
  result.levels.indiaVix.changePct = null;
  assert.match(render(), /Unavailable from Zerodha/);
  assert.doesNotMatch(render(), /vs previous close|₹6,272|Brent/);
});
