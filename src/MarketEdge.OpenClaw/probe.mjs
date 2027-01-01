#!/usr/bin/env node
// Run explicitly in a staged revision, never from a health probe or automatic startup.
import { readFileSync, writeFileSync } from 'node:fs';

const config = JSON.parse(readFileSync('/home/node/.openclaw/openclaw.json', 'utf8'));
const provider = config.models.providers['microsoft-foundry'];
const key = process.env[provider.apiKey.id];
const base = process.env.MEC_FOUNDRY_BASE_URL;
if (!key || !/^https:\/\/[a-z0-9-]+\.(openai|services\.ai|cognitiveservices)\.azure\.com\/openai\/v1$/.test(base)
    || provider.models.map(m => m.id).join(',') !== 'gpt-6-sol,gpt-6.3-astra') {
  throw new Error('Expected a configured Foundry resource with Sol and Astra.');
}
for (const { id } of provider.models) {
  writeFileSync(`/tmp/mec-probe-${id}`, 'attempted', { flag: 'wx', mode: 0o600 });
  const response = await fetch(`${base}/responses`, {
    method: 'POST', redirect: 'error', signal: AbortSignal.timeout(60000),
    headers: { 'api-key': key, 'Content-Type': 'application/json' },
    body: JSON.stringify({ model: id, input: 'Reply only with OK.', store: false,
      reasoning: { effort: 'low' }, max_output_tokens: 256 }),
  });
  if (!response.ok) throw new Error(`${id}: HTTP ${response.status}; no retries.`);
  const reply = await response.json();
  const model = reply.model?.replace(/-\d{4}-\d{2}-\d{2}$/, '');
  if (reply.status !== 'completed' || model !== id
      || !reply.output?.some(m => m.type === 'message' && m.content?.some(p => p.type === 'output_text' && p.text.trim() === 'OK'))) {
    throw new Error(`${id}: incomplete or unexpected response; no retries.`);
  }
  console.log(`${id}: verified`);
}
console.log(`Verified revision: ${process.env.CONTAINER_APP_REVISION}`);
