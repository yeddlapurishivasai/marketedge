// Run inside a network-isolated replica with the fixture identities from the deployment tests.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const WebSocket = require('ws');

const origin = 'https://mec.fixture.centralindia.azurecontainerapps.io';
const owner = '11111111-1111-1111-1111-111111111111';
const tenant = '22222222-2222-2222-2222-222222222222';
const headers = {
  Host: new URL(origin).host,
  'X-Forwarded-Proto': 'https',
  'X-Forwarded-For': '192.0.2.40',
  'X-MS-CLIENT-PRINCIPAL-ID': owner,
  'X-MS-CLIENT-PRINCIPAL': Buffer.from(JSON.stringify({
    auth_typ: 'aad', claims: [{ typ: 'tid', val: tenant }, { typ: 'oid', val: owner }],
  })).toString('base64'),
};

function check(path, status, requestHeaders = headers) {
  return new Promise((resolve, reject) => {
    http.get(`http://127.0.0.1:8080${path}`, { headers: requestHeaders }, res => {
      res.resume();
      if (res.statusCode !== status) reject(new Error(`${path}: HTTP ${res.statusCode}`));
      else resolve();
    }).on('error', reject);
  });
}

async function test() {
  assert.equal(process.env.MEC_ORIGIN, origin);
  await check('/chat', 403, { Host: headers.Host });
  await check('/chat', 200);
  await check('/settings/mcp', 200);
  await check('/oauth/provider/callback', 410);
  const html = fs.readFileSync('/app/dist/control-ui/index.html', 'utf8');
  const { buildId, version } = JSON.parse(html.match(/globalThis\.OPENCLAW_CONTROL_UI_BUILD_INFO=(.*?);<\/script>/)[1]);
  const socket = new WebSocket('ws://127.0.0.1:8080/', { origin, headers });
  const timeout = setTimeout(() => { throw new Error('WebSocket timeout'); }, 15000);
  socket.on('message', raw => {
    const reply = JSON.parse(raw);
    if (reply.event === 'connect.challenge') {
      socket.send(JSON.stringify({ type: 'req', id: 'owner', method: 'connect', params: {
        minProtocol: 4, maxProtocol: 4, role: 'operator', scopes: ['operator.admin', 'operator.read', 'operator.write'],
        client: { id: 'openclaw-control-ui', version, buildId, mode: 'webchat', platform: 'web' },
      } }));
    }
    if (reply.type === 'res') {
      assert.ok(reply.ok, reply.error?.message);
      assert.ok(reply.payload.auth.scopes.includes('operator.admin'));
      console.log('Owner-only HTTP, callback and native WebSocket authentication passed.');
      clearTimeout(timeout);
      socket.close();
    }
  });
}
test();
