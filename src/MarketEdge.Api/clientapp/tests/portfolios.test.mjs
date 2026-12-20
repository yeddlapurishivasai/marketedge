import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';
import { createElement, Fragment, useEffect, useState } from 'react';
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
  const creation = { ...form, market: 'india', capital: 12000.25, strategy: 'index_derivatives_intraday' };
  const settings = { ...form, revision: 3 };
  const requestId = 'c0d59705-807e-4167-9960-b3fe73e84bd0';
  const withdrawal = { amount: -17.125, requestId, note: 'Paper withdrawal' };
  const initialEdit = { amount: 100, requestId, note: '', expectedRevision: 3, adjustInitial: true };
  const path = `/api/portfolios/${portfolio.id}`;
  assert.deepEqual(await api.createPortfolio(creation), portfolio);
  await api.savePortfolioSettings(portfolio.id, settings);
  await api.adjustPortfolioCapital(portfolio.id, initialEdit);
  await api.adjustPortfolioCapital(portfolio.id, withdrawal);
  await api.closePortfolioPosition(portfolio.id, 'position-open', requestId);
  const paperClose = { requestId, price: 12.5, observedAt: at, source: 'simulated' };
  await api.recordPortfolioClose(portfolio.id, 'contract/1', paperClose);
  assert.deepEqual(calls, [
    ['/api/portfolios', 'POST', creation],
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
  const render = (row, workerOnline = true) => renderToStaticMarkup(createElement(PortfolioRuns, {
    row: { name: portfolio.name, version: 2, nightlyEnabled: true, nightlyTime: '22:00', model: 'Example', ...row },
    snapshot: { marketOpen: false, workerOnline }, stale: false, refresh() {},
  }));
  const scheduled = render({});
  assert.match(scheduled, /Scheduled/);
  assert.doesNotMatch(scheduled, /Stop today|Stop review|Running/);
  const pending = render({ review: { id: 'job', status: 'queued', at } });
  assert.match(pending, /Queued/);
  assert.match(pending, /Stop review/);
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
      { id: 'c', at, kind: 'created', detail: 'Claw portfolio created.' },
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
  assert.doesNotMatch(html, /Claw|undefined|null/);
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
  assert.doesNotMatch(html, /Claw/);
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
