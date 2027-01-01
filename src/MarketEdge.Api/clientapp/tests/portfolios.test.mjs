import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';
import { createElement, Fragment, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import * as jsxRuntime from 'react/jsx-runtime';
import ts from 'typescript';

function transpile(file, require) {
  const source = readFileSync(new URL(`../src/${file}`, import.meta.url), 'utf8');
  const compiled = ts.transpileModule(source, {
    compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022, jsx: ts.JsxEmit.ReactJSX },
  }).outputText;
  const sandbox = { exports: {}, require, URLSearchParams };
  vm.runInNewContext(compiled, sandbox);
  return sandbox.exports;
}

function loadApi(authFetch) {
  return transpile('portfoliosApi.ts', id => {
    assert.equal(id, './api');
    return { authFetch };
  });
}

const portfolio = {
  id: '36a6c381-67b1-42b0-98ba-657a0e38e766', name: 'Paper Swing', market: 'india',
  currency: 'INR', strategy: 'long_swing', archived: false, revision: 3,
  instructions: 'Prefer liquid stocks.',
  maxPositionAllocationPct: 20,
  cash: 10025.375, initialCapital: 12000.25, contributedCapital: 12000.25, equity: null, realizedPnl: -1.375,
  totalOpenRiskAmount: 3.6315, lastRunAt: null,
};
const at = '2026-11-27T13:00:00Z';
const detail = {
  portfolio,
  watchlistPlan: { targetSession: '2026-11-30', publishedAt: at },
  positions: [
    { id: 'position-pending', ticker: 'PAPER1', quantity: 1, entry: 20.25, initialStop: 19.2, currentStop: 20,
      status: 'open', lastPrice: null, markAt: null, source: 'simulation', realizedPnl: null, initialRiskAmount: 1.08945, openRiskAmount: 0.29025 },
    { id: 'position-open', ticker: 'PAPER2', quantity: 2, entry: 23.625, initialStop: 21, currentStop: 22,
      status: 'open', lastPrice: 25.25, markAt: at, source: 'simulation', realizedPnl: null, initialRiskAmount: 5.33925, openRiskAmount: 3.34125 },
    { id: 'position-closed', ticker: 'PAPER3', quantity: 3, entry: 10, initialStop: 9, currentStop: 9,
      status: 'closed', lastPrice: 9, markAt: at, source: 'simulation', realizedPnl: -1.375, initialRiskAmount: 3.057, openRiskAmount: 0 },
  ],
  watchlist: [
    { id: 'watch-active', ticker: 'WATCH1', rank: 1, confidence: 0.875, reason: 'Strong relative performance.',
      targetSession: '2026-11-30', firstSession: '2026-11-30', lastSession: '2026-12-02', status: 'active',
      trigger: 42, maxEntry: 43.125, stop: 40, maxQuantity: 3 },
    { id: 'watch-expired', ticker: 'WATCH2', rank: 2, confidence: 0.625, reason: 'Expired idea.',
      targetSession: '2026-11-30', firstSession: '2026-11-30', lastSession: '2026-12-02', status: 'expired',
      trigger: 30, maxEntry: 31, stop: 29, maxQuantity: 2 },
  ],
  activity: [{ id: 'event-1', kind: 'created', at, detail: 'Trading is simulated.' }],
  ledger: [{ id: 'ledger-1', kind: 'opening', amount: 12000.25, at, note: 'Opening balance' }],
  commands: [
    { id: 'command-pending', positionId: 'position-pending', status: 'pending', at },
    { id: 'command-completed', positionId: 'position-closed', status: 'completed', at },
  ],
};

test('list and detail use shared authenticated reads without scheduling work or altering decimals', async () => {
  const calls = [];
  const api = loadApi(async (path, init) => {
    calls.push({ path, init });
    return Response.json(calls.length === 1 ? [portfolio] : detail);
  });
  const { signal } = new AbortController();
  assert.deepEqual(await api.fetchPortfolios(signal), [portfolio]);
  assert.deepEqual(await api.fetchPortfolio(portfolio.id, signal), detail);
  assert.deepEqual(calls.map(({ path, init }) => [path, init.method ?? 'GET', init.signal]), [
    ['/api/portfolios', 'GET', signal],
    [`/api/portfolios/${portfolio.id}`, 'GET', signal],
  ]);
});

test('only Sahi Start Live sends the confirmed option premium target', async () => {
  const calls = [];
  const api = loadApi(async (path, init) => {
    calls.push([path, init.method, JSON.parse(init.body)]);
    return new Response(null, { status: 204 });
  });
  await api.setLive('one', 'start', 'sahi-link', 17.5);
  await api.setLive('two', 'start', 'kite-link');
  await api.setLive('one', 'stop', 'permission');
  assert.deepEqual(calls, [
    ['/api/portfolios/one/execution/start', 'POST', { version: 'sahi-link', targetPercent: 17.5 }],
    ['/api/portfolios/two/execution/start', 'POST', { version: 'kite-link' }],
    ['/api/portfolios/one/execution/stop', 'POST', { version: 'permission' }],
  ]);
});

test('daily commands never rewrite recurring settings or include a client clock', async () => {
  const calls = [];
  const api = loadApi(async (path, init) => {
    calls.push([path, init.method, JSON.parse(init.body)]);
    return Response.json({ status: 'queued' });
  });
  const settings = { version: 1, autoStart: true, nightlyEnabled: false, nightlyTime: '05:30',
    budgetUsd: 0.25, modelId: 'model', accountId: 'account', destinationIds: ['a', 'b'] };
  await api.saveAutomation('a/b', settings);
  await api.setDaily('a/b', true, 2);
  await api.setDaily('a/b', false, 3);
  await api.requestWatchlist('a/b', 4);
  const confirmed = { settings, targetSession: '2026-12-21' };
  await api.requestWatchlist('a/b', settings.version, confirmed);
  await api.requestWatchlist('a/b', settings.version, { ...confirmed, forceAttempt: 2 });
  const base = '/api/portfolios/a%2Fb';
  assert.deepEqual(calls, [
    [`${base}/schedule`, 'PUT', settings],
    [`${base}/daily/start`, 'POST', { version: 2 }],
    [`${base}/daily/stop`, 'POST', { version: 3 }],
    [`${base}/watchlist/run`, 'POST', { version: 4 }],
    [`${base}/watchlist/run`, 'POST', { version: settings.version, ...confirmed }],
    [`${base}/watchlist/run`, 'POST', { version: settings.version, ...confirmed, forceAttempt: 2 }],
  ]);
});

test('monitor polls one market without caching and stops only the requested review', async () => {
  const calls = [];
  const api = loadApi(async (path, init) => {
    calls.push([path, init.method ?? 'GET', init.cache, init.body]);
    return Response.json({ portfolios: [] });
  });
  await api.fetchPortfolioMonitor('india', new AbortController().signal);
  await api.stopWatchlist('p/1', 'job/2');
  assert.deepEqual(calls, [
    ['/api/portfolios/monitor?market=india', 'GET', 'no-store', undefined],
    ['/api/portfolios/p%2F1/watchlist/job%2F2/stop', 'POST', undefined, undefined],
  ]);
});

test('nightly history stays scoped to the portfolio and follows the exclusive server cursor', async () => {
  const calls = [];
  const api = loadApi(async (path, init) => {
    calls.push([path, init.method ?? 'GET', init.cache, init.signal]);
    return Response.json({ runs: [], nextBefore: '2026-12-15:3' });
  });
  const { signal } = new AbortController();
  const first = await api.fetchNightlyRuns('p/1', undefined, signal);
  await api.fetchNightlyRuns('p/1', first.nextBefore, signal);
  assert.deepEqual(calls, [
    ['/api/portfolios/p%2F1/watchlist/runs', 'GET', 'no-store', signal],
    ['/api/portfolios/p%2F1/watchlist/runs?before=2026-12-15%3A3', 'GET', 'no-store', signal],
  ]);
});

test('writes send the exact JSON contract with unchanged revisions, request IDs, and signed decimal amounts', async () => {
  const calls = [];
  const api = loadApi(async (path, init) => {
    calls.push([path, init.method, JSON.parse(init.body)]);
    assert.equal(init.headers['Content-Type'], 'application/json');
    return Response.json(portfolio);
  });
  const form = { name: portfolio.name, instructions: portfolio.instructions,
    maxPositionAllocationPct: 20 };
  const settings = { ...form, revision: 3 };
  const requestId = 'c0d59705-807e-4167-9960-b3fe73e84bd0';
  const withdrawal = { amount: -17.125, requestId, note: 'Paper withdrawal' };
  const initialEdit = { amount: 100, requestId, note: '', expectedRevision: 3, adjustInitial: true };
  const path = `/api/portfolios/${portfolio.id}`;
  await api.savePortfolioSettings(portfolio.id, settings);
  await api.adjustPortfolioCapital(portfolio.id, initialEdit);
  await api.adjustPortfolioCapital(portfolio.id, withdrawal);
  await api.closePortfolioPosition(portfolio.id, 'position-open', requestId);
  const paperClose = { requestId, price: 12.5, observedAt: at, source: 'simulated' };
  await api.recordPortfolioClose(portfolio.id, 'contract/1', paperClose);
  assert.deepEqual(calls, [
    [`${path}/settings`, 'PUT', settings],
    [`${path}/capital`, 'POST', initialEdit],
    [`${path}/capital`, 'POST', withdrawal],
    [`${path}/positions/position-open/close`, 'POST', { requestId }],
    [`${path}/positions/contract%2F1/close-simulated`, 'POST', paperClose],
  ]);
});

test('remove, void, cancel and archive are distinct authenticated DELETEs accepting an empty 204', async () => {
  const calls = [];
  const api = loadApi(async (path, init) => {
    calls.push([path, init.method, init.body]);
    return new Response(null, { status: 204 });
  });
  await api.removePortfolioWatchItem(portfolio.id, 'watch/1');
  await api.voidPortfolioPosition(portfolio.id, 'position/2');
  await api.cancelPortfolioCommand(portfolio.id, 'command/3');
  await api.archivePortfolio(portfolio.id);
  const path = `/api/portfolios/${portfolio.id}`;
  assert.deepEqual(calls, [
    [`${path}/watchlist/watch%2F1`, 'DELETE', undefined],
    [`${path}/positions/position%2F2`, 'DELETE', undefined],
    [`${path}/commands/command%2F3`, 'DELETE', undefined],
    [path, 'DELETE', undefined],
  ]);
});

test('preserves revision conflicts, validation details, and authorization failures', async () => {
  for (const [response, expected] of [
    [Response.json({ title: 'Portfolio changed. Refresh and retry.' }, { status: 409 }), 'Portfolio changed. Refresh and retry.'],
    [Response.json({ errors: { Name: ['Enter a name.'] } }, { status: 400 }), 'Enter a name.'],
    [new Response(null, { status: 403 }), 'You do not have permission for this portfolio request.'],
  ]) {
    const api = loadApi(async () => response);
    await assert.rejects(api.fetchPortfolio(portfolio.id), error =>
      error instanceof api.PortfolioApiError && error.status === response.status && error.message === expected);
  }
});

const display = transpile('portfolioDisplay.ts', () => { throw new Error('Unexpected display dependency'); });

test('an active review appears immediately in nightly history before the history fetch finishes', () => {
  const { PortfolioNightlyRuns } = transpile('pages/PortfolioNightlyRuns.tsx', id => {
    if (id === 'react/jsx-runtime') return jsxRuntime;
    if (id === 'react') return { useEffect, useState };
    if (id === 'lucide-react') return { History: () => null };
    if (id === './PortfolioRuns') return { StopReviewButton: ({ jobId }) => `Stop ${jobId}` };
    assert.equal(id, '../portfoliosApi');
    return {};
  });
  const html = renderToStaticMarkup(createElement(PortfolioNightlyRuns, {
    id: portfolio.id, name: portfolio.name, latest: { id: 'active-job', at, status: 'running' },
    stage: 'Analyzing candidates', online: true, refresh() {},
  }));
  assert.match(html, /Nightly run history[\s\S]*In progress[\s\S]*Analyzing candidates[\s\S]*Stop active-job/);
  assert.doesNotMatch(html, /No nightly runs|Loading nightly runs/);
});

test('portfolio links select a workspace on the same market board, including tab links', () => {
  for (const market of ['india', 'us']) {
    const board = display.portfolioLink(market);
    for (const tab of ['positions', 'watchlist', 'activity', 'settings']) {
      const link = new URL(display.portfolioLink(market, 'p/1 & 2', tab), 'https://example.invalid');
      assert.equal(link.pathname, board);
      assert.equal(link.searchParams.get('portfolio'), 'p/1 & 2');
      assert.equal(link.searchParams.get('tab') ?? 'positions', tab);
    }
  }
});

test('the run panel separates scheduled and active runs and keeps stop available on lost heartbeat', () => {
  const { PortfolioRuns } = transpile('pages/PortfolioRuns.tsx', id => {
    if (id === 'react/jsx-runtime') return jsxRuntime;
    if (id === 'react') return { useState };
    if (id === 'lucide-react') return { Sun: () => null, Moon: () => null, Square: () => null };
    if (id === '../portfolioDisplay') return display;
    return {};
  });
  const render = (row, workerOnline = true, readOnly = false) => renderToStaticMarkup(createElement(PortfolioRuns, {
    row: { name: portfolio.name, version: 2, nightlyEnabled: true, nightlyTime: '22:00', model: 'Example', ...row },
    snapshot: { marketOpen: false, workerOnline, readOnly }, stale: false, refresh() {},
  }));
  const scheduled = render({});
  assert.match(scheduled, /Scheduled/);
  assert.doesNotMatch(scheduled, /Stop today|Stop review|Running/);
  const pending = render({ review: { id: 'job', status: 'queued', at } });
  assert.match(pending, /Queued/);
  assert.match(pending, /Stop review/);
  const viewer = render({ startedAt: at, review: { id: 'job', status: 'queued', at } }, true, true);
  assert.match(viewer, /Running.*Queued/s);
  assert.doesNotMatch(viewer, /Stop today|Stop review|Start today/);
  const running = render({ review: { id: 'job', status: 'running', at }, reviewStage: 'Analyzing candidates' });
  assert.match(running, /Running/);
  assert.match(running, /Analyzing candidates/);
  assert.doesNotMatch(running, /Stop today/);
  const offline = render({ startedAt: at }, false);
  assert.match(offline, /Not reporting/);
  assert.match(offline, /Stop today/);
  assert.doesNotMatch(offline, /Running|Stop review/);
});

const dailyLedger = transpile('pages/PortfolioDailyLedger.tsx', id => {
  if (id === 'react/jsx-runtime') return jsxRuntime;
  if (id === 'react') return { useEffect, useState };
  if (id === '../portfolioDisplay') return display;
  if (id === './PortfolioDailyLedger.css') return {};
  assert.equal(id, '../portfolioActivityApi');
  return { fetchPortfolioActivity() { throw new Error('No reads during render'); } };
});

const { PortfolioHistory, PortfolioMetrics } = transpile('pages/PortfolioHistory.tsx', id => {
  if (id === 'react/jsx-runtime') return jsxRuntime;
  if (id === 'react') return { Fragment, useState };
  if (id === 'lucide-react') return { ChevronDown: () => null };
  if (id === './PortfolioDailyLedger') return dailyLedger;
  assert.equal(id, '../portfolioDisplay');
  return display;
});
const handlers = {
  onRemoveWatchItem() {}, onClosePosition() {}, onVoidPosition() {}, onCancelCommand() {},
};

test('watchlist shows the full trading-day lifetime until the exchange publishes an expiry', () => {
  const html = renderHistory('watchlist', { ...detail,
    watchlist: [{ ...detail.watchlist[0], lastSession: null }, detail.watchlist[1]],
  });
  assert.match(html, /After 10 trading sessions from 2026-11-30/);
  assert.match(html, /Expires<\/dt><dd>2026-12-02/);
});

function renderHistory(view, data = detail, disabled = false) {
  return renderToStaticMarkup(createElement(PortfolioHistory, { view, detail: data, disabled, ...handlers }));
}

test('history renders only the selected view and only offers valid actions', () => {
  const html = renderHistory('positions');
  assert.match(html, />Positions<\/h2>/);
  assert.match(html, />Close requests<\/h2>/);
  assert.doesNotMatch(html, />Watchlist<\/h2>|>Activity<\/h2>/);
  assert.match(html, /aria-label="Request close for PAPER1" disabled=""/);
  assert.match(html, /aria-label="Request close for PAPER2">/);
  assert.match(html, /aria-label="Void PAPER1 position">/);
  assert.doesNotMatch(html, /aria-label="(?:Request close for PAPER3|Void PAPER3 position)"/);
  assert.match(html, /aria-label="Cancel close command command-pending">/);
  assert.doesNotMatch(html, /aria-label="Cancel close command command-completed"/);
  assert.match(html, /portfolio-pnl is-gain">\+₹/);
  assert.match(html, /portfolio-pnl is-loss">-₹/);
  const watch = renderHistory('watchlist');
  assert.match(watch, />2026-11-30</);
  assert.match(watch, /aria-label="Remove WATCH1 from watchlist">/);
  assert.doesNotMatch(watch, /aria-label="Remove WATCH2 from watchlist"|>Positions<\/h2>/);
  const activity = renderHistory('activity');
  assert.match(activity, />Activity<\/h2>/);
  assert.match(activity, /Loading activity…/);
  assert.doesNotMatch(activity, /Opening balance|Trading is simulated|>Ledger<\/h2>/);
});

test('activity uses a separate authenticated read and an exclusive exchange-day cursor', async () => {
  const calls = [];
  const page = { days: [], timeZone: 'Asia/Kolkata', nextBefore: '2026-11-23' };
  const { fetchPortfolioActivity } = transpile('portfolioActivityApi.ts', id => {
    assert.equal(id, './api');
    return { authFetch: async (url, init) => {
      calls.push([url, init.method ?? 'GET', init.signal]);
      return calls.length > 2 ? new Response(null, { status: 403 }) : Response.json(page);
    } };
  });
  const { signal } = new AbortController();
  const first = await fetchPortfolioActivity('paper/1', undefined, signal);
  assert.deepEqual(first, page);
  await fetchPortfolioActivity('paper/1', first.nextBefore, signal);
  assert.deepEqual(calls, [
    ['/api/portfolios/paper%2F1/activity', 'GET', signal],
    ['/api/portfolios/paper%2F1/activity?before=2026-11-23', 'GET', signal],
  ]);
  await assert.rejects(fetchPortfolioActivity('other'), /not available to this user/);
});

test('daily activity keeps same-tick order, exchange times, unavailable data and collapsed raw history', () => {
  const base = { at, ticker: 'ABC', quantity: 2, price: 22.5, previousStop: null, stop: null, fee: null, realizedPnl: null };
  const page = { timeZone: 'Asia/Kolkata', nextBefore: null, days: [
    { date: '2026-11-27', trades: [
      { ...base, id: '1', kind: 'stop_move', previousStop: 21, stop: 23, reason: 'protect_profit' },
      { ...base, id: '2', kind: 'exit', fee: 0.045, realizedPnl: -1.25, reason: 'stop_exit' },
      { ...base, id: '3', kind: 'entry', reason: null },
    ], details: [
      { id: 'a', at, kind: 'opening', amount: 500, detail: 'Opening balance' },
      { id: 'b', at, kind: 'watchlist_added', detail: 'WATCH1' },
      { id: 'c', at, kind: 'created', detail: 'Legacy portfolio created.' },
    ] },
    { date: '2026-11-25', trades: [], details: [] },
  ] };
  const html = renderToStaticMarkup(createElement(dailyLedger.PortfolioActivityDays, { page, currency: 'INR' }));
  assert.match(html, /1 Entry<\/span><span>1 Exit<\/span><span>1 SL update/);
  assert.match(html, /2026-11-27[\s\S]*18:30:00[\s\S]*ABC · SL update[\s\S]*ABC · Exit[\s\S]*ABC · Entry[\s\S]*2026-11-25/);
  assert.match(html, /Old stop<\/dt><dd>₹21\.00[\s\S]*New stop<\/dt><dd>₹23\.00/);
  assert.match(html, /protect profit/);
  assert.match(html, /Fee<\/dt><dd>₹0\.045/);
  assert.match(html, /is-loss">-₹1\.25/);
  assert.match(html, /Reason: <\/span>—/);
  assert.match(html, /<details><summary>Funding[\s\S]*₹500\.00[\s\S]*Opening balance[\s\S]*Approved watchlist additions[\s\S]*<\/details>/);
  assert.match(html, /Paper portfolio created\./);
  assert.doesNotMatch(html, /Legacy portfolio|undefined|null/);
  assert.match(html, /No trades or stop changes/);
});

test('archived history keeps its records but has no write actions', () => {
  const archived = { ...detail, portfolio: { ...portfolio, archived: true } };
  const html = renderHistory('positions', archived) + renderHistory('watchlist', archived);
  assert.match(html, /PAPER1/);
  assert.match(html, /WATCH1/);
  assert.doesNotMatch(html, /aria-label="(?:Request close|Void |Remove |Cancel close command)|>Actions</);
  assert.match(html, /aria-label="Show PAPER1 details"/);
});

test('expanded details distinguish an immutable entry thesis from a conditional challenger', () => {
  const held = { setup: 'Original base', confirmation: 'Close above 20', invalidation: 'Loss of 19',
    priorityRationale: 'The original choice at entry' };
  const challenger = { ...held, setup: 'Higher-low reclaim', priorityRationale: 'Tighter invalidation than the alternative' };
  const data = { ...detail, positionTheses: { 'position-open': { entryThesis: held, replacement: null } },
    watchlist: [{ ...detail.watchlist[0], entryThesis: challenger,
      replacement: { positionId: 'position-open', reason: 'Improving demand vs a stalled holding' } }] };
  const watch = renderHistory('watchlist', data);
  assert.match(watch, /Higher-low reclaim/);
  assert.match(watch, /Tighter invalidation than the alternative/);
  assert.match(watch, /Conditional replacement for PAPER2/);
  assert.match(watch, /Improving demand vs a stalled holding/);
  assert.match(watch, /not a close order/);
  const positions = renderHistory('positions', data);
  assert.match(positions, /The original choice at entry/);
  assert.doesNotMatch(positions, /Higher-low reclaim/);
  assert.match(renderHistory('watchlist'), /No structured entry thesis was recorded/);
});

test('nightly reviews separate candidates, conditional retests, blocked entries and audit history without mutating server order', () => {
  const setup = (reviewState, rank, reviewPriority, status = 'active') => Object.freeze({
    ...detail.watchlist[0], id: reviewState + rank, ticker: reviewState.toUpperCase() + rank,
    rank, status, reviewState, reviewPriority,
  });
  const watchlist = [
    setup('keep', 8, 1),
    setup('suspend', 2, null),
    setup('wait_for_retest', 3, 3),
    setup('review_unavailable', 4, null),
    setup('keep', 1, 2),
    setup('retire', 5, null, 'omitted'),
    setup('unreviewed', 6, null),
    { ...detail.watchlist[1], ticker: 'EXPIRED' },
  ];
  const before = JSON.stringify(watchlist);
  const html = renderHistory('watchlist', { ...detail, watchlist });
  const section = id => html.match(new RegExp(`<section[^>]*id="portfolio-watchlist-${id}"[\\s\\S]*?</section>`))?.[0] ?? '';
  const candidates = section('candidates');
  assert.match(candidates, /Entry candidates \(3\)/);
  assert.match(candidates, /Retained after review/);
  assert.match(candidates, /Not yet reviewed/);
  assert.ok(candidates.indexOf('KEEP8') < candidates.indexOf('KEEP1'), 'retain effective server order, not original rank order');
  assert.match(candidates, /Priority 1 · original rank 8 · active/);
  assert.doesNotMatch(candidates, /SUSPEND2|WAIT_FOR_RETEST3|REVIEW_UNAVAILABLE4|RETIRE5|EXPIRED/);
  assert.match(section('retest'), /WAIT_FOR_RETEST3/);
  assert.match(section('retest'), /Above buy zone - wait for retest/);
  assert.match(html, /Not executable now\. Only conditionally eligible if a future fresh candle returns/);
  assert.match(section('blocked'), /Entry blocked \(2\)/);
  assert.match(section('blocked'), /Entry suspended/);
  assert.match(section('blocked'), /Review unavailable - entry blocked/);
  assert.match(section('blocked'), /original rank 2 · active/);
  assert.match(section('blocked'), /aria-label="Remove SUSPEND2 from watchlist"/);
  assert.match(section('history'), /Watchlist history \(2\)/);
  assert.match(section('history'), /Retired/);
  assert.match(section('history'), /original rank 5 · omitted/);
  assert.match(section('history'), /EXPIRED/);
  assert.doesNotMatch(section('history'), /aria-label="Remove /);
  assert.equal(JSON.stringify(watchlist), before);
});

test('review metadata and reasons remain separate from the immutable accepted setup and thesis', () => {
  const original = detail.watchlist[0];
  const entryThesis = { setup: 'Original accepted base', confirmation: 'Original confirmation',
    invalidation: 'Original invalidation', priorityRationale: 'Original capital rationale' };
  const html = renderHistory('watchlist', { ...detail, watchlist: [{
    ...original, entryThesis, reviewState: 'keep', reviewPriority: 9,
    reviewedForSession: '2026-12-03', reviewedAt: at,
    reviewReason: 'Nightly check: preserve the original setup.',
  }] });
  assert.match(html, /Priority 9 · original rank 1 · active/);
  assert.match(html, /Review reason:<\/strong> Nightly check: preserve the original setup/);
  assert.match(html, /Review session 2026-12-03/);
  assert.ok(html.includes(`Reviewed ${display.displayTime(at)}`));
  assert.match(html, /Original accepted rank<\/dt><dd>1/);
  assert.match(html, /Original trigger<\/dt><dd>₹42\.00/);
  assert.match(html, /Original max entry<\/dt><dd>₹43\.125/);
  assert.match(html, /Original stop<\/dt><dd>₹40\.00/);
  assert.match(html, /First session<\/dt><dd>2026-11-30/);
  assert.match(html, /Expires<\/dt><dd>2026-12-02/);
  assert.match(html, /Original rationale:<\/strong> Strong relative performance/);
  assert.match(html, /Original entry thesis<\/dt><dd>Original accepted base/);
  for (const text of [entryThesis.confirmation, entryThesis.invalidation, entryThesis.priorityRationale])
    assert.ok(html.includes(text));
  assert.match(html, /A review does not confirm current prices or mean buy now/);
});

test('missing or null optional review metadata preserves legacy setups and original rank priority', () => {
  const legacy = renderHistory('watchlist');
  assert.match(legacy, /Priority 1 · original rank 1 · active/);
  assert.match(legacy, /Not yet reviewed/);
  assert.match(legacy, /Review reason:<\/strong> No review reason recorded/);
  const nullable = renderHistory('watchlist', { ...detail, watchlist: [{
    ...detail.watchlist[0], reviewState: 'unreviewed', reviewPriority: null,
    reviewedForSession: null, reviewedAt: null, reviewReason: null,
  }] });
  assert.match(nullable, /Priority 1 · original rank 1 · active/);
  assert.match(nullable, /Review session<\/dt><dd>—/);
  assert.match(nullable, /Reviewed at<\/dt><dd>—/);
  assert.doesNotMatch(nullable, />null<|>undefined</);
  assert.match(renderHistory('watchlist', { ...detail, watchlist: [] }), /No watchlist setups yet/);
});

test('compact tables keep P&L in the summary row and guard actions in collapsed details', () => {
  const html = renderHistory('positions');
  assert.match(html, /aria-expanded="false" aria-controls="position-detail-position-open"/);
  assert.match(html, /<tr id="position-detail-position-open" hidden=""[^>]*>[\s\S]*?Request close for PAPER2/);
  assert.match(html, /portfolio-pnl is-gain[^<]*>[^<]*<\/span><small[^>]*>[^<]*<\/small><\/td><td><button/);
  const watch = renderHistory('watchlist');
  assert.match(watch, /aria-controls="watch-detail-watch-active"/);
  assert.match(watch, /<tr id="watch-detail-watch-active" hidden=""[^>]*>[\s\S]*?Strong relative performance/);
  assert.match(html, /<details class="portfolio-past"><summary>Closed and voided positions \(1\)[\s\S]+PAPER3/);
  assert.match(watch, /<td data-label="Stop">₹40\.00<\/td>/);
  assert.match(watch, /<details class="portfolio-past"><summary>Watchlist history \(1\)[\s\S]+WATCH2/);
});

test('position rows show return on entry value and current stop distance to the mark', () => {
  const rows = renderHistory('positions').split('<tr>').map(chunk => chunk.split('</tr>')[0]);
  const row = ticker => rows.find(chunk => chunk.includes(`scope="row">${ticker}<small>`));
  assert.match(row('PAPER2'), /₹22\.00<small[^>]*>12\.87% below last/);
  assert.match(row('PAPER2'), /Unrealized return on entry value, before fees">\+6\.88%/);
  assert.match(row('PAPER3'), /Realized return on entry value">-4\.58%/);
  assert.match(row('PAPER1'), /₹20\.00<small[^>]*>—/);
  assert.match(row('PAPER1'), /Unrealized return on entry value, before fees">—/);
  assert.doesNotMatch(row('PAPER3'), /portfolio-stop-distance/);
  assert.equal(display.stopDistance(102, 100), '2.00% above last');
  assert.equal(display.stopDistance(100, 100), 'At last price');
  assert.equal(display.stopDistance(100, 0), '—');
  assert.equal(display.positionReturn(0, 100, 2), '0.00%');
  assert.equal(display.positionReturn(10, 0, 1), '—');
});

test('a refresh disables actions and unavailable equity is not displayed as zero', () => {
  const html = renderHistory('positions', detail, true) + renderHistory('watchlist', detail, true);
  assert.match(html, /aria-label="Request close for PAPER2" disabled=""/);
  assert.match(html, /aria-label="Remove WATCH1 from watchlist" disabled=""/);
  assert.match(html, /aria-label="Cancel close command command-pending" disabled=""/);
  const metrics = renderToStaticMarkup(createElement(PortfolioMetrics, { portfolio }));
  assert.match(metrics, /Portfolio equity<\/dt><dd>Unavailable<\/dd>/);
  assert.match(metrics, /₹10,025\.375/);
});

test('agent derivatives show contracts and direction, use server P&L, and distinguish collateral from risk at a stop', () => {
  const contract = { ...detail.positions[1], ticker: 'INDEX SEP 6000 CALL', origin: 'agent', direction: 'short',
    instrumentType: 'option', quantity: 2, contractMultiplier: 50, entry: 20, lastPrice: 15,
    entryCost: 2000, unrealizedPnl: 500, initialStop: 0, currentStop: 0 };
  const html = renderHistory('positions', { ...detail, positions: [contract] });
  assert.match(html, /short · 2 option contracts × 50/);
  assert.match(html, /Legacy simulation/);
  assert.match(html, /No Swing stop/);
  assert.match(html, /Entry collateral ₹2,000\.00/);
  assert.match(html, /aria-label="Record simulated close for INDEX SEP 6000 CALL"/);
  assert.match(html, /portfolio-pnl is-gain">\+₹500\.00/);
  assert.match(html, /Unrealized return on entry value, before fees">\+25\.00%/);
  assert.doesNotMatch(html, /Initial stop<\/dt>|Open risk at stop<\/dt>/);
  const metrics = renderToStaticMarkup(createElement(PortfolioMetrics,
    { portfolio: { ...portfolio, agentReservedCapital: 2000, hasUnboundedOpenRisk: true } }));
  assert.match(metrics, /Swing risk at stop/);
  assert.match(metrics, /Non-Swing collateral: ₹2,000\.00/);
  assert.match(metrics, /Open short losses can exceed collateral\./);
});

test('risk uses server amounts, distinguishes original risk, and remains visible without marks', () => {
  const html = renderHistory('positions');
  assert.match(html, /Risk ₹0\.29025/);
  assert.match(html, /Risk ₹3\.34125/);
  assert.match(html, /Initial risk ₹3\.057/);
  assert.match(html, /Initial trade risk<\/dt><dd>₹5\.33925/);
  const totals = (totalOpenRiskAmount, equity) => renderToStaticMarkup(createElement(PortfolioMetrics,
    { portfolio: { ...portfolio, totalOpenRiskAmount, equity } }));
  assert.match(totals(45.25, 1000), /Total open risk<\/dt><dd>₹45\.25<\/dd>.*4\.53% of equity/);
  assert.match(totals(45.25, null), /Total open risk<\/dt><dd>₹45\.25<\/dd>.*At current stops/);
  assert.match(totals(0, 1000), /Total open risk<\/dt><dd>₹0\.00<\/dd>.*0\.00% of equity/);
});

test('capital popup preview separates initial edits from funding and rejects an overdraft', () => {
  for (const [mode, input, delta, cashAfter] of [
    ['initial', '12000.25', 0, 10025.375],
    ['initial', '12000.250001', 0.000001, 10025.375001],
    ['deposit', '20.5', 20.5, 10045.875],
    ['withdrawal', '20.5', -20.5, 10004.875],
  ]) {
    const result = display.capitalEdit(input, portfolio.initialCapital, portfolio.cash, mode);
    assert.equal(result.amount, delta);
    assert.equal(result.cashAfter, cashAfter);
  }
  assert.match(display.capitalEdit('12000', portfolio.initialCapital, portfolio.cash, 'withdrawal').error, /Not enough/);
  assert.equal(display.capitalEdit('25', 100, -100, 'deposit').cashAfter, -75);
  assert.equal(display.capitalEdit('25', 100, -1e21, 'deposit').amount, 25);
  assert.equal(display.capitalEdit('25', 100, 1e21, 'withdrawal').amount, -25);
  assert.match(display.capitalEdit('25', 100, -100, 'withdrawal').error, /Not enough/);
  assert.match(display.capitalEdit('1.0000001', portfolio.initialCapital, portfolio.cash, 'deposit').error, /six decimal/);
});

const scalping = transpile('scalpingDisplay.ts', () => { throw new Error('Unexpected display dependency'); });
const astra = { id: 'astra', version: 3, enabled: true, keyConfigured: true, deployment: 'alias', baseModel: 'gpt-6.3-astra-2026-12-01',
  name: 'Review deployment', inputRate: 1, outputRate: 3, contextTokens: 10000, outputTokens: 2000 };
const other = { ...astra, id: 'other', name: 'GPT-6.3 Astra', baseModel: null, deployment: 'gpt-5' };
const saved = { version: 4, accountId: null, lots: 1, modelId: 'other', modelVersion: 3, budgetUsd: 1.25, autoStart: false, destinationIds: ['d'] };

test('scalping controls and simulations are distinct, versioned, scoped to the portfolio and read-only on playback', async () => {
  const calls = [];
  const api = loadApi(async (path, init) => {
    calls.push([path, init.method ?? 'GET', init.body ? JSON.parse(init.body) : init.cache]);
    return Response.json({ id: 'run' });
  });
  const { signal } = new AbortController();
  const id = 'book/one';
  const path = '/api/portfolios/book%2Fone';
  const simulation = { requestId: 'one', date: '2026-12-01', version: 4, modelId: 'astra', modelVersion: 3, budgetUsd: null, sendTelegram: false };
  await api.fetchScalping(id, signal);
  await api.saveScalping(id, saved);
  await api.setScalping(id, 'start', 5);
  await api.setScalping(id, 'pause', 6);
  await api.setScalping(id, 'stop', 7);
  await api.setScalping(id, 'restart', 8);
  await api.fetchScalpRun(id, 'run/one', false, signal);
  const topics = [{ id: 'd', version: 8, botVersion: 2 }];
  await api.startSimulation(id, { ...simulation, topics });
  const optedIn = { ...simulation, requestId: 'two', sendTelegram: true, topics };
  await api.startSimulation(id, optedIn);
  await api.fetchSimulations(id, signal);
  await api.fetchScalpRun(id, 'run/one', true, signal);
  assert.deepEqual(calls, [
    [`${path}/scalping`, 'GET', 'no-store'],
    [`${path}/scalping`, 'PUT', saved],
    [`${path}/scalping/start`, 'POST', { version: 5 }],
    [`${path}/scalping/pause`, 'POST', { version: 6 }],
    [`${path}/scalping/stop`, 'POST', { version: 7 }],
    [`${path}/scalping/restart`, 'POST', { version: 8 }],
    [`${path}/scalping/runs/run%2Fone`, 'GET', 'no-store'],
    [`${path}/simulations`, 'POST', simulation],
    [`${path}/simulations`, 'POST', optedIn],
    [`${path}/simulations`, 'GET', 'no-store'],
    [`${path}/simulations/run%2Fone`, 'GET', 'no-store'],
  ]);
});

test('default is the first available Astra by underlying ID, never a display name or replacement for a stale selection', () => {
  const models = [
    other,
    { ...astra, id: 'disabled', enabled: false },
    { ...astra, id: 'no-key', keyConfigured: false },
    { ...astra, id: 'unsupported', supported: false },
    { ...astra, id: 'bad-date', baseModel: 'gpt-6.3-astra-2026-02-29' },
    astra,
    { ...astra, id: 'later', baseModel: null, deployment: 'gpt-6.3-astra' },
  ];
  assert.equal(scalping.initialChoice(models, null).modelId, 'astra');
  assert.equal(scalping.initialChoice(models.slice(-1), null).modelId, 'later');
  assert.equal(scalping.initialChoice(models.slice(0, 5), null).modelId, '');
  assert.equal(scalping.initialChoice([], null).modelId, '');
  const choice = scalping.initialChoice(models, saved);
  assert.equal(scalping.selectedModel(models, choice), other);
  for (const modelId of ['disabled', 'no-key', 'unsupported', 'missing']) {
    assert.equal(scalping.selectedModel(models, scalping.initialChoice(models, { ...saved, modelId })), undefined);
  }
  assert.equal(scalping.selectedModel(models, { ...choice, modelVersion: 2 }), undefined);
  assert.equal(scalping.selectedModel([astra], choice), undefined);
});

test('simulation may only post to the entire, still verified daily subscription set', () => {
  const catalog = { botConfigured: true, botVersion: 2, destinations: [
    { id: 'another', enabled: true, version: 1, botVersion: 2 },
    { id: 'd', enabled: true, version: 8, botVersion: 2, chatId: 'private', messageThreadId: 4 },
  ] };
  assert.equal(scalping.dailyTopics(catalog, saved).canSend, true);
  assert.deepEqual(scalping.dailyTopics(catalog, saved).destinations.map(d => d.id), ['d']);
  const { topics } = scalping.dailyTopics(catalog, saved);
  assert.deepEqual(Array.from(topics, t => ({ ...t })), [{ id: 'd', version: 8, botVersion: 2 }]);
  catalog.destinations[1].version++;
  assert.notEqual(JSON.stringify(scalping.dailyTopics(catalog, saved).topics), JSON.stringify(topics));
  for (const destinationIds of [[], ['d', 'missing']]) {
    assert.equal(scalping.dailyTopics(catalog, { ...saved, destinationIds }).canSend, false);
    assert.equal(scalping.dailyTopics(catalog, { ...saved, destinationIds }).topics, undefined);
  }
  assert.equal(scalping.dailyTopics({ ...catalog, botVersion: 3 }, saved).canSend, false);
  assert.equal(scalping.dailyTopics({ ...catalog, botConfigured: false }, saved).canSend, false);
  delete catalog.destinations[1].version;
  assert.equal(scalping.dailyTopics(catalog, saved).canSend, false);
});

const scalpView = {
  run: { id: 'run', date: '2026-12-01', model: 'Pinned review model', status: 'completed', source: 'Candle approximation',
    minutes: 2, points: 3, entries: 1, spentUsd: 0.15, priced: 0, unsettled: 1, net: null, gross: null,
    sent: 2, pending: 0, failed: 1, sendTelegram: true },
  bars: [
    { start: '2026-12-01T14:30:00Z', open: 500, high: 505, low: 499, close: 502 },
    { start: '2026-12-01T14:31:00Z', open: 502, high: 503, low: 498, close: 499 },
  ],
  events: [
    { at: '2026-12-01T14:30:12Z', kind: 'review', detail: 'Approval at 12 seconds' },
    { at: '2026-12-01T14:31:00Z', kind: 'entry', side: 'PUT', price: 502, stop: 503.5, target: 499, detail: 'Modeled open', cash: 900 },
    { at: '2026-12-01T14:32:00Z', kind: 'exit', side: 'PUT', price: 499, points: 3, detail: 'Target reached', message: 'Simulation exit' },
    { at: '2026-12-01T14:32:00Z', kind: 'summary', detail: 'Final report', points: 3 },
  ],
  lossLimit: 1, profitLimit: 2, cash: 925,
};

test('playback exposes completed bars only, preserves same-time trades and never double-counts the day summary', () => {
  const frames = scalping.playbackFrames(scalpView);
  assert.equal(frames.length, 6);
  assert.equal(scalping.visibleRun(scalpView, frames[0]).bars.length, 0);
  const entry = scalping.visibleRun(scalpView, frames[2]);
  assert.equal(entry.open.side, 'PUT');
  assert.equal(entry.bars.length, 1);
  assert.equal(entry.cash, 900);
  assert.equal(entry.points, 0);
  assert.equal(entry.events.length, 2);
  const exit = scalping.visibleRun(scalpView, frames[4]);
  assert.equal(exit.open, undefined);
  assert.equal(exit.points, 3);
  assert.equal(exit.events.length, 3);
  assert.equal(scalping.visibleRun(scalpView, frames[5]).points, 3);
  assert.equal(scalping.exchangeTime('us', '2026-07-01T13:30:00Z'), '09:30:00');
  assert.equal(scalping.exchangeTime('us', '2026-12-01T14:30:00Z'), '09:30:00');
  assert.equal(scalping.exchangeDate('india', new Date('2026-12-01T19:00:00Z')), '2026-12-02');
});

function scalpModule(file, overrides = {}) {
  return transpile(`pages/${file}.tsx`, id => ({
    'react/jsx-runtime': jsxRuntime,
    react: { useState, useEffect, useMemo },
    'react-router-dom': { Link: 'a' },
    'lucide-react': { Activity: 'i', StepBack: 'i', StepForward: 'i', Play: 'i', Send: 'i', Settings2: 'i', FlaskConical: 'i' },
    '../brokersApi': { fetchBrokers() { throw new Error('Unexpected broker request'); } },
    '../portfolioDisplay': display,
    '../scalpingDisplay': scalping,
    './ScalpChart': { ScalpChart: ({ bars }) => `Chart with ${bars.length} bars` },
    './useScalpRead': { useScalpRead: (_read, _interval, _revision, suspended) => {
      assert.equal(suspended, true, 'US settings must not look up broker accounts');
      return {};
    } },
    ...overrides,
  })[id]);
}

test('daily restart is distinct from resume and only enabled after an eligible stop', () => {
  function render(status, requested = false, restartBlocker = null, readOnly = false) {
    const today = { ...scalpView, run: { ...scalpView.run, status, restartBlocker } };
    const data = { today, history: [today.run], settings: saved, online: true, running: status === 'running' && !requested,
      stopRequestedAt: requested ? '2026-12-01T15:00:00Z' : null };
    const { ScalpingWorkbench } = scalpModule('ScalpingWorkbench', {
      react: { useCallback, useEffect, useMemo, useRef, useState },
      'lucide-react': { Radio: 'i', Play: 'i', Pause: 'i', Square: 'i' },
      '../portfolioCatalogApi': { fetchPortfolioCatalog() {} },
      './ScalpRun': { ScalpRun: () => null },
      './useScalpRead': { useScalpRead: () => ({ data, asOf: new Date('2026-12-01T15:01:00Z') }) },
    });
    return renderToStaticMarkup(createElement(ScalpingWorkbench, {
      id: portfolio.id, market: 'us', portfolio, tab: 'positions', disabled: false, refreshVersion: 0, readOnly,
    }));
  }
  assert.match(render('running'), /Pause entries.*Stop session/s);
  assert.doesNotMatch(render('running', false, null, true), /Pause entries|Stop session|Start today|Set up daily session/);
  assert.match(render('paused'), /Start today.*Stop session/s);
  assert.match(render('locked'), /Stop session/);
  assert.match(render('running', true), /Stop requested/);
  assert.match(render('stopped', true), /Restart session.*Missed signals are skipped/s);
  assert.doesNotMatch(render('stopped', true), /disabled=""|Start today|Pause entries|Stop session/);
  assert.match(render('stopped', true, 'Daily loss limit reached.'), /disabled="".*Restart session.*Daily loss limit reached/s);
  assert.match(render('restarting'), /Restarting.*Stop session/s);
  assert.doesNotMatch(render('restarting'), /Start today|Pause entries|Restart session/);
  for (const status of ['running', 'stopping'])
    assert.doesNotMatch(render(status, true), /Start today|Pause entries|Stop session|Restart session/);
  assert.equal(scalping.isProcessing('stopping'), true);
  assert.equal(scalping.isProcessing('stopped'), false);
});

test('a modeled open is not revealed until the minute confirming it arrives', () => {
  const at = '2026-12-18T14:46:00Z';
  const observedAt = '2026-12-18T14:47:02Z';
  const view = { bars: [{ start: at }], events: [{ at, observedAt, kind: 'entry', side: 'CALL' }] };
  const frames = scalping.playbackFrames(view);
  assert.equal(scalping.visibleRun(view, frames[0]).entries, 0);
  assert.equal(frames[1].at, Date.parse(observedAt));
  assert.equal(scalping.visibleRun(view, frames[1]).entries, 1);
});

test('scrubbing hides future messages, statistics, cash, delivery and terminal state; QQQ has no option ledger', () => {
  const render = (market, cursor, view = scalpView) => {
    const { ScalpRun } = scalpModule('ScalpRun', {
      react: { useEffect, useMemo, useState: initial => useState(initial === null ? cursor : initial) },
    });
    return renderToStaticMarkup(createElement(ScalpRun, { market, view, simulation: true }));
  };
  const prefix = render('india', 2);
  assert.match(prefix, /Open PUT[\s\S]*Chart with 1 bars[\s\S]*Modeled open/);
  assert.match(prefix, /₹900/);
  assert.doesNotMatch(prefix, /Final report|₹925|Simulation exit|completed|pending settlement|2 sent|0\.15/);
  const full = render('us', null);
  assert.match(full, /Pinned review model · Candle approximation/);
  assert.match(full, /2 sent · 0 pending · 1 failed or uncertain/);
  assert.match(full, /Target reached[\s\S]*Simulation exit[\s\S]*Final report/);
  assert.doesNotMatch(full, /₹|Cash|cash|INR|Options priced|pending settlement/);
  assert.match(render('india', null), /1 pending settlement/);
  const partial = render('india', null, {
    ...scalpView, run: { ...scalpView.run, entries: 2, priced: 1 },
    events: [{ ...scalpView.events[2], gross: 22, net: 17 }, ...scalpView.events],
  });
  assert.match(partial, /Gross INR · partial<\/dt><dd>₹22\.00[\s\S]*Est\. net INR · partial<\/dt><dd>₹17\.00/);
  const premium = { symbol: 'TEST', expiry: '2026-12-22', strike: 25750, right: 'CE', units: 65, entry: 112.5 };
  const priced = { ...scalpView, events: scalpView.events.map(e =>
    e.kind === 'entry' ? { ...e, premium: { ...premium, basis: '1m open' },
      message: '**BUY NIFTY 25750 CE (CALL)**\nExpiry: 22 Dec 2026' }
      : e.kind === 'exit' ? { ...e, premium: { ...premium, basis: '1m close', exit: 91.25 } } : e) };
  const prices = render('india', null, priced);
  assert.match(prices, /25750 CE · 2026-12-22[\s\S]*65 units[\s\S]*Option entry ₹112\.50[\s\S]*Option exit ₹91\.25/);
  assert.match(prices, /Candle estimate · 1m close/);
  assert.match(prices, /<pre><strong>BUY NIFTY 25750 CE \(CALL\)<\/strong>\nExpiry: 22 Dec 2026<\/pre>/);
  assert.doesNotMatch(prices, /\*\*BUY/);
  assert.doesNotMatch(render('india', 2, priced), /Option exit|91\.25/);
  const empty = { ...scalpView, run: { ...scalpView.run, entries: 0 }, events: [] };
  assert.match(render('us', null, empty), /Session completed with no trades/);
  assert.match(render('us', null, { ...empty, scanCount: 241 }), /241 scans[\s\S]*No qualifying setup/);
  const waiting = { ...empty, scanCount: 1, run: { ...empty.run, status: 'running' },
    events: [{ at: scalpView.events[0].at, kind: 'setup', side: 'PUT', detail: 'ema: VWAP' }] };
  assert.match(render('india', null, waiting), /Checking PUT setup with Pinned review model/);
  const rejected = { ...empty, scanCount: 2,
    events: [...waiting.events, { ...scalpView.events[0], decision: 'rejected', reused: true, detail: 'REJECT' }] };
  assert.match(render('india', null, rejected), /1 rejected[\s\S]*Recorded review/);
  assert.doesNotMatch(render('india', null, rejected), /No qualifying setup/);
  const failed = { ...rejected, events: [...rejected.events, { ...scalpView.events[0], decision: 'failed',
    reused: false, detail: 'Review failed (HTTP 429 TooManyRequests); no paid retry.' }] };
  assert.match(render('india', null, failed), /1 rejected[\s\S]*1 failed review[\s\S]*HTTP 429 TooManyRequests/);
  assert.match(render('india', null, { ...failed, run: empty.run }), /Completed with warnings/);
  assert.doesNotMatch(render('india', 0, failed), /1 failed review|HTTP 429/);
  const locked = { ...waiting, scanCount: 241, events: [...rejected.events,
    { ...waiting.events[0], at: scalpView.events[2].at, notReviewed: 'Daily loss limit reached.' }] };
  const lockedHtml = render('india', null, locked);
  assert.match(lockedHtml, /2 technical setups[\s\S]*1 model review[\s\S]*1 not sent for review/);
  assert.match(lockedHtml, /Not sent for review · Daily loss limit reached/);
  assert.doesNotMatch(lockedHtml, /Checking PUT setup/);
  assert.doesNotMatch(render('india', 0, locked), /Daily loss limit reached|241 scans/);
  assert.doesNotMatch(render('us', null, { ...empty, bars: [] }), /Session completed with no trades/);
});

test('daily and simulation forms isolate US points, preserve saved non-Astra choices and default to no external activity', () => {
  const fields = scalpModule('ScalpSettingsForm');
  const { SimulationForm } = scalpModule('ScalpSimulation', { './ScalpSettingsForm': fields });
  const catalog = { models: [astra, other, { ...astra, id: 'off', enabled: false, name: 'Unavailable' }],
    botConfigured: true, botVersion: 1, destinations: [{ id: 'd', name: 'Verified', messageThreadId: 4, version: 3, botVersion: 1, enabled: true }] };
  const props = { id: 'book', market: 'us', disabled: false, catalog, today: '2026-12-01' };
  const daily = renderToStaticMarkup(createElement(fields.ScalpSettingsForm, { ...props, saved: null }));
  assert.match(daily, /value="astra" selected/);
  assert.match(daily, /value="off" disabled=""[^>]*>Unavailable · Disabled/);
  assert.match(daily, /Choose when to start/);
  assert.doesNotMatch(daily, /Broker login|Read account|Option lots|INR/);
  const simulation = (market, settings, defaultAccount = 'Masked default') => renderToStaticMarkup(createElement(SimulationForm, {
    ...props, market, dashboard: { settings, defaultAccount },
  }));
  const us = simulation('us', saved);
  assert.match(us, /value="other" selected/);
  assert.match(us, /Verified · thread 4/);
  assert.doesNotMatch(us, /checked=|Masked default|Read account|Broker login|Option lots|INR/);
  assert.match(simulation('india', null), /Masked default[\s\S]*Save daily settings[\s\S]*value="astra" selected/);
  const india = simulation('india', saved);
  assert.match(india, /Masked default · Connected/);
  assert.doesNotMatch(india, /name="account"|Set up or sign in|Choose or connect a default data account/);
  assert.match(simulation('india', saved, null), /Choose or connect a default data account/);
});
