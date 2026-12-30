import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';
import * as jsxRuntime from 'react/jsx-runtime';
import { renderToStaticMarkup } from 'react-dom/server';
import ts from 'typescript';

function client(authFetch, assign) {
  const source = readFileSync(new URL('../src/brokersApi.ts', import.meta.url), 'utf8');
  const compiled = ts.transpileModule(source, {
    compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 },
  }).outputText;
  const exports = {};
  vm.runInNewContext(compiled, { exports, require: () => ({ authFetch }), URL, window: { location: { assign } } });
  return exports;
}

test('Sahi code goes only in the login body, and changing data default is an explicit action', async () => {
  const calls = [];
  const api = client(async (path, init) => {
    assert.equal(init.cache, 'no-store');
    calls.push([path, init.method, init.body && JSON.parse(init.body)]);
    return init.method === 'POST' ? Response.json({ connected: true }) : new Response(null, { status: 204 });
  }, assert.fail);
  await api.login({ id: 'one', broker: 'sahi' }, '012345');
  await api.login({ id: 'two', broker: 'sahi' });
  await api.login({ id: 'two', broker: 'sahi' }, undefined, true);
  await api.setDataDefault('one');
  await api.disconnect('two');
  assert.deepEqual(calls, [
    ['/api/india/brokers/one/login', 'POST', { code: '012345' }],
    ['/api/india/brokers/two/login', 'POST', {}],
    ['/api/india/brokers/two/login', 'POST', { allowOrders: true }],
    ['/api/india/brokers/one/data-default', 'PUT', undefined],
    ['/api/india/brokers/two/session', 'DELETE', undefined],
  ]);
});

test('only the official Kite login endpoint can navigate the browser', async () => {
  const seen = [];
  const account = { id: 'one', broker: 'zerodha' };
  const start = loginUrl => client(async () => Response.json({ loginUrl }), url => seen.push(url)).login(account);
  for (const url of ['https://kite.zerodha.com.other.invalid/connect/login', 'https://kite.zerodha.com/path',
    'http://kite.zerodha.com/connect/login', 'https://user@kite.zerodha.com/connect/login']) {
    await assert.rejects(start(url), /Invalid broker login/);
  }
  const official = 'https://kite.zerodha.com/connect/login?v=3';
  await start(official);
  assert.deepEqual(seen, [official]);
});

test('only the account needing authentication offers a login form', async () => {
  const accounts = [
    { id: 'one', broker: 'zerodha', label: 'Primary', maskedId: '***1', status: 'connected', isDataDefault: true,
      expiresAt: '2026-12-21T00:30:00Z' },
    { id: 'two', broker: 'sahi', label: 'Other', maskedId: '***2', status: 'relogin-required', usesTotp: true },
  ];
  const source = readFileSync(new URL('../src/pages/BrokersPage.tsx', import.meta.url), 'utf8');
  const { outputText } = ts.transpileModule(source, { compilerOptions: {
    module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022, jsx: ts.JsxEmit.ReactJSX,
  } });
  const state = [];
  let index = 0;
  const modules = {
    'react/jsx-runtime': jsxRuntime,
    'react-router-dom': { Link: 'a', useSearchParams: () => [new URLSearchParams()] },
    'lucide-react': { ChevronLeft: 'i', Plus: 'i', RefreshCw: 'i' },
    '../auth/AuthProvider': { useAuth: () => ({ enabled: true, accountId: 'owner' }) },
    '../brokersApi': { fetchBrokers: async () => ({ accounts, kiteRedirectUrl: 'https://example.org/callback' }) },
    react: {
      useState(initial) {
        const i = index++;
        if (i === state.length) state.push(typeof initial === 'function' ? initial() : initial);
        return [state[i], value => { state[i] = value; }];
      },
      useEffect(effect) { if (!state[0]) effect(); },
    },
  };
  const sandbox = { exports: {}, require: id => modules[id], AbortController, window: { addEventListener() {} } };
  vm.runInNewContext(outputText, sandbox);
  const render = () => { index = 0; return renderToStaticMarkup(sandbox.exports.default()); };
  render();
  await new Promise(setImmediate);
  const [kite, sahi] = render().match(/<article\b.*?<\/article>/gs);
  assert.match(kite, /Connected.*Expires.*Disconnect/s);
  assert.doesNotMatch(kite, /Re-login|<form/);
  assert.match(sahi, /Login required.*Authenticator code.*Re-login/s);
  accounts[0].status = 'relogin-required';
  assert.equal(render().match(/Re-login/g).length, 2);
});
