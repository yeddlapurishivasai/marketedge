import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';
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
  await api.setDataDefault('one');
  await api.disconnect('two');
  assert.deepEqual(calls, [
    ['/api/india/brokers/one/login', 'POST', { code: '012345' }],
    ['/api/india/brokers/two/login', 'POST', {}],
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
