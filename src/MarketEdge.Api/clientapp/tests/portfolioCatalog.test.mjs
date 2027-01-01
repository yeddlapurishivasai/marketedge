import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';
import * as jsxRuntime from 'react/jsx-runtime';
import { renderToStaticMarkup } from 'react-dom/server';
import ts from 'typescript';

function load(file, modules = {}) {
  const source = readFileSync(new URL(`../src/${file}`, import.meta.url), 'utf8');
  const { outputText } = ts.transpileModule(source, { compilerOptions: {
    module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022, jsx: ts.JsxEmit.ReactJSX,
  } });
  const sandbox = { exports: {}, require: id => modules[id], AbortController,
    setTimeout: (callback, delay) => setTimeout(callback, delay).unref(), clearTimeout };
  vm.runInNewContext(outputText, sandbox);
  return sandbox.exports;
}

test('OpenClaw launches settings and chat separately without sharing the MarketEdge tab', () => {
  const { default: OpenClawPage } = load('pages/OpenClawPage.tsx', {
    'react/jsx-runtime': jsxRuntime,
    'lucide-react': { Bot: 'span', ExternalLink: 'span', Link2: 'span', MessagesSquare: 'span' },
  });
  const login = 'https://mec02.fixture.centralindia.azurecontainerapps.io/.auth/login/aad?post_login_redirect_uri=';
  const links = { connect: login + '/settings/mcp', chat: login + '/chat' };
  const html = renderToStaticMarkup(OpenClawPage({ links }));
  const anchors = [...html.matchAll(/<a (.*?)>(.*?)<\/a>/g)];
  assert.equal(anchors.length, 2);
  for (const [url, label] of [[links.connect, 'Connect TheWrap'], [links.chat, 'Open Chat']]) {
    const link = anchors.find(([, , text]) => text.includes(label));
    assert.ok(link?.[1].includes(`href="${url}"`));
    assert.match(link[1], /target="_blank"/);
    assert.match(link[1], /rel="noopener noreferrer"/);
  }
});

const model = {
  id: 'm', version: 3, name: 'Swing', enabled: true, keyConfigured: true,
  endpoint: 'https://example.openai.azure.com/openai/v1/responses', deployment: 'example',
  inputRate: 2.123456, outputRate: 10, contextTokens: 64000, outputTokens: 2048,
};
const catalog = { models: [model], botVersion: 2, botConfigured: true, destinations: [] };
const base = '/api/portfolios/catalog';

test('outbound setup accepts only private topic links and extracts numeric destinations', () => {
  const { parseTopicLink } = load('telegramTopicLink.ts');
  for (const link of ['https://t.me/c/1234567890/42', 'https://t.me/c/1234567890/42/88', 'https://t.me/c/1234567890/88?thread=42']) {
    assert.deepEqual({ ...parseTopicLink(link) }, { chatId: '-1001234567890', messageThreadId: 42 });
  }
  for (const link of ['https://t.me.evil.test/c/123/42', 'http://t.me/c/123/42', 'https://t.me/+invite', 'https://t.me/c/123/1', 'https://t.me/c/123/0', 'https://t.me/c/123/2147483648']) {
    assert.equal(parseTopicLink(link), null);
  }
});

test('catalog reads project only public fields, suppress stale topics and never echo credentials on disable', async () => {
  const calls = [];
  const authFetch = async (path, init) => {
    calls.push([path, init.method ?? 'GET', init.body && JSON.parse(init.body), init.cache, init.redirect]);
    return init.method ? new Response(null, { status: 204 }) : Response.json({
      ...catalog, token: 'secret', models: [{ ...model, apiKey: 'secret', protectedKey: 'secret' }],
      destinations: [{ id: 'd', version: 2, name: 'Group', chatId: '-10012', messageThreadId: 3,
        enabled: true, botVersion: 1, protectedToken: 'secret' }],
    });
  };
  const api = load('portfolioCatalogApi.ts', { './api': { authFetch } });
  const result = await api.fetchPortfolioCatalog();
  assert.doesNotMatch(JSON.stringify(result), /secret/);
  assert.equal(result.destinations[0].enabled, false);
  await api.savePortfolioModel({ ...result.models[0], enabled: false, apiKey: '' });
  const expected = { ...model, enabled: false };
  delete expected.keyConfigured;
  assert.deepEqual(calls, [
    [base, 'GET', undefined, 'no-store', 'error'],
    [base + '/models', 'PUT', expected, 'no-store', 'error'],
  ]);
});

test('an unsupported base model is identified without displaying a provider error or key', async () => {
  const authFetch = async () => Response.json({ title: 'private upstream detail' }, { status: 422 });
  const api = load('portfolioCatalogApi.ts', { './api': { authFetch } });
  await assert.rejects(api.savePortfolioModel({ ...model, baseModel: 'unknown' }), error =>
    /base model/i.test(error.message) && !/private|Telegram/.test(error.message));
});

test('bot writes are never retried and transport details are not displayed', async () => {
  const calls = [];
  const authFetch = async (path, init) => {
    calls.push([path, init.method, JSON.parse(init.body)]);
    return Response.json({ title: 'token: private upstream detail' }, { status: 409 });
  };
  const api = load('portfolioCatalogApi.ts', { './api': { authFetch } });
  await assert.rejects(api.savePortfolioBot(5, 'synthetic'), error => !error.message.includes('private'));
  assert.deepEqual(calls, [[base + '/bot', 'PUT', { version: 5, token: 'synthetic' }]]);
});

function page(name, api, signedIn = true) {
  const state = [];
  const effects = [];
  let hook;
  let effectIndex;
  const react = {
    useState(initial) {
      const index = hook++;
      if (index === state.length) state.push(initial);
      return [state[index], value => { state[index] = typeof value === 'function' ? value(state[index]) : value; }];
    },
    useEffect(effect, deps) {
      const index = effectIndex++;
      const previous = effects[index];
      if (previous && deps.every((value, i) => Object.is(previous.deps[i], value))) return;
      previous?.cleanup?.();
      effects[index] = { deps, cleanup: effect() };
    },
  };
  const ui = load('pages/PortfolioCatalog.tsx', {
    'react/jsx-runtime': jsxRuntime, 'lucide-react': { Plus: 'span', RefreshCw: 'span' },
    '../auth/AuthProvider': { useAuth: () => ({ enabled: signedIn, accountId: signedIn ? 'user' : undefined }) },
    '../telegramTopicLink': load('telegramTopicLink.ts'),
    '../portfolioCatalogApi': api,
    './useTelegramIdentity': load('pages/useTelegramIdentity.ts', { react, '../portfolioCatalogApi': api }),
    react,
  });
  function elements(node) {
    if (Array.isArray(node)) return node.flatMap(elements);
    if (!node?.props) return [];
    if (typeof node.type === 'function') return elements(node.type(node.props));
    return [node, ...elements(node.props.children)];
  }
  function find(predicate) {
    hook = effectIndex = 0;
    return elements(ui[name]()).find(predicate)?.props;
  }
  return {
    button: text => find(el => el.type === 'button' && String(el.props.children).includes(text)),
    input: match => find(el => el.type === 'input' && match(el.props)),
    submit: () => find(el => el.type === 'form').onSubmit({ preventDefault() {} }),
    html: () => { hook = effectIndex = 0; return renderToStaticMarkup(ui[name]()); },
  };
}

test('Telegram shows the real bot and group separately from the saved topic labels, even after a lookup failure', async () => {
  const destinations = ['India Swing', 'US Swing'].map((name, i) => ({
    id: String(i), name, version: 1, botVersion: 2, enabled: true, chatId: '-10012345', messageThreadId: 42 + i,
  }));
  const calls = [];
  let offline = false;
  const authFetch = async path => {
    calls.push(path);
    if (path === base) return Response.json({ ...catalog, destinations });
    if (offline) return Response.json({ title: 'private details' }, { status: 502 });
    return Response.json({ botVersion: 2, botId: '1234', name: 'My Bot', username: 'MyBot',
      groupTitles: { '-10012345': 'Trading & alerts' }, token: 'secret' });
  };
  const telegram = page('TelegramPage', load('portfolioCatalogApi.ts', { './api': { authFetch } }));
  async function render() {
    telegram.html();
    await new Promise(setImmediate);
    telegram.html();
    await new Promise(setImmediate);
    return telegram.html();
  }
  const html = await render();
  assert.match(html, /My Bot \(@MyBot\) · Bot ID 1234/);
  assert.equal(html.match(/Trading &amp; alerts/g).length, 2);
  assert.match(html, /India Swing · Topic 42/);
  assert.match(html, /US Swing · Topic 43/);
  assert.doesNotMatch(html, /secret/);
  assert.deepEqual(calls, [base, base + '/telegram-identity']);
  offline = true;
  telegram.button('Refresh').onClick();
  const fallback = await render();
  assert.match(fallback, /Bot details unavailable/);
  assert.match(fallback, /Group name unavailable/);
  assert.match(fallback, /US Swing · Topic 43 · Group ID -10012345/);
  assert.doesNotMatch(fallback, /private details|MyBot/);
});

test('model editor requires a replacement key only after changing the endpoint', async () => {
  const models = page('ModelsPage', { fetchPortfolioCatalog: async () => catalog });
  models.html();
  await Promise.resolve();
  models.button('Edit').onClick();
  const key = () => models.input(input => input.type === 'password');
  assert.equal(key().required, false);
  assert.equal(key().defaultValue, undefined);
  models.input(input => input.type === 'url').onChange({ target: { value: model.endpoint.replace('example', 'other') } });
  assert.equal(key().required, true);
  assert.match(models.html(), /Advanced.*pricing/);
  assert.match(models.html(), /gpt-6\.3-astra/);
  assert.match(page('ModelsPage', {}, false).html(), /Sign in/);
});

test('editing the link invalidates confirmation; only the tested numeric topic is submitted', async () => {
  const calls = [];
  const authFetch = async (path, init) => {
    if (!init.method) return Response.json(catalog);
    calls.push([path, JSON.parse(init.body)]);
    return path.endsWith('/test') ? Response.json({ receipt: 'proof', expiresAt: new Date(Date.now() + 600000).toISOString() })
      : new Response(null, { status: 204 });
  };
  const telegram = page('TelegramPage', load('portfolioCatalogApi.ts', { './api': { authFetch } }));
  telegram.html();
  await new Promise(setImmediate);
  telegram.button('Add destination').onClick();
  telegram.input(input => input.maxLength === 120).onChange({ target: { value: 'Desk' } });
  const edit = link => telegram.input(input => input.type === 'url').onChange({ target: { value: link } });
  edit('https://t.me/c/12345/1');
  assert.equal(telegram.button('Send test').disabled, true);
  edit('https://t.me/c/12345/42/56');
  assert.equal(telegram.button('I saw the test'), undefined);
  telegram.submit();
  await new Promise(setImmediate);
  assert.ok(telegram.button('I saw the test'));
  edit('https://t.me/c/12345/43');
  assert.equal(telegram.button('I saw the test'), undefined);
  telegram.submit();
  await new Promise(setImmediate);
  telegram.button('I saw the test').onClick();
  const topic = { id: null, version: 0, name: 'Desk', botVersion: 2, chatId: '-10012345', messageThreadId: 43 };
  assert.deepEqual(calls, [
    [base + '/destinations/test', { ...topic, messageThreadId: 42 }],
    [base + '/destinations/test', topic],
    [base + '/destinations', { destination: topic, receipt: 'proof' }],
  ]);
});
