const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const { writeFileSync } = require('node:fs');

// The test container has no network. Substitute just the provider response, not the executable.
writeFileSync('/tmp/provider.cjs', `
  globalThis.fetch = async (url, options) => {
    const body = JSON.parse(options.body);
    if (url !== 'https://test.services.ai.azure.com/openai/v1/responses' ||
        options.redirect !== 'error' || body.store !== false || options.headers['api-key'] !== 'fixture') {
      throw new Error('Unexpected request');
    }
    return Response.json({status: 'completed', model: body.model + '-2026-12-01',
      output: [{type: 'message', content: [{type: 'output_text', text: 'OK'}]}]});
  };
`);
const run = () => spawnSync('/home/node/mec-probe', [], {
  encoding: 'utf8',
  env: { ...process.env, NODE_OPTIONS: '--require=/tmp/provider.cjs', MEC_FOUNDRY_KEY: 'fixture',
    MEC_FOUNDRY_BASE_URL: 'https://test.services.ai.azure.com/openai/v1', CONTAINER_APP_REVISION: 'mec--test' },
});
const result = run();
assert.equal(result.status, 0, result.stderr);
assert.equal(result.stdout, 'gpt-6-sol: verified\ngpt-6.3-astra: verified\nVerified revision: mec--test\n');
assert.match(run().stderr, /EEXIST/);
