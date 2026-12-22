import type { Market } from './api';
import type { CatalogModel, PortfolioCatalog } from './portfolioCatalogApi';
import type { ScalpRunView, ScalpSettings } from './portfoliosApi';

export const exchangeZone = { india: 'IST', us: 'ET' };
const zones = { india: 'Asia/Kolkata', us: 'America/New_York' };
const clock = (timeZone: string) => new Intl.DateTimeFormat('en-GB', {
  timeZone, hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23',
});
const clocks = { india: clock(zones.india), us: clock(zones.us) };

export function exchangeTime(market: Market, at: string | number) {
  return clocks[market].format(new Date(at));
}

export function exchangeDate(market: Market, at: Date) {
  return new Intl.DateTimeFormat('sv-SE', { timeZone: zones[market] }).format(at);
}

function isAstra(model: CatalogModel) {
  const base = model.baseModel ?? model.deployment;
  if (base === 'gpt-6.3-astra') return true;
  const date = /^gpt-6\.3-astra-(\d{4}-\d{2}-\d{2})$/.exec(base)?.[1];
  return !!date && !date.startsWith('0000') && Number.isFinite(Date.parse(date)) && new Date(date).toISOString().startsWith(date);
}

export function modelProblem(model: CatalogModel) {
  if (!model.enabled) return 'Disabled';
  if (!model.keyConfigured) return 'Key missing';
  if (model.supported === false || !model.deployment) return 'Unsupported model';
  if (!(model.inputRate > 0 && model.outputRate > 0 && model.outputTokens >= 16 && model.contextTokens > model.outputTokens))
    return 'Invalid pricing or token limits';
}

export type ModelChoice = { modelId: string; modelVersion: number };

export function initialChoice(models: CatalogModel[], saved: ModelChoice | null): ModelChoice {
  if (saved) return { modelId: saved.modelId, modelVersion: saved.modelVersion };
  const first = models.find(model => isAstra(model) && !modelProblem(model));
  return { modelId: first?.id ?? '', modelVersion: first?.version ?? 0 };
}

export function selectedModel(models: CatalogModel[], choice: ModelChoice) {
  return models.find(model => model.id === choice.modelId && model.version === choice.modelVersion && !modelProblem(model));
}

export function dailyTopics(catalog: PortfolioCatalog, settings: ScalpSettings | null) {
  const ids = settings?.destinationIds ?? [];
  const destinations = catalog.destinations.filter(d => ids.includes(d.id) && d.enabled && d.botVersion === catalog.botVersion);
  const canSend = catalog.botConfigured && ids.length > 0 && ids.length === destinations.length &&
    destinations.every(d => Number.isInteger(d.version) && Number.isInteger(d.botVersion));
  const topics = canSend ? destinations.map(({ id, version, botVersion }) => ({ id, version, botVersion })) : undefined;
  return { destinations, topics, canSend };
}

// A day lock (or pause) blocks entries, not the remaining observations or exits.
export const isProcessing = (status: string) => !['completed', 'failed', 'stopped'].includes(status);

export interface PlaybackFrame { at: number; barCount: number; eventCount: number }

// A start-stamped candle's high, low and close are observable only a minute later.
// Keep server event order even when multiple events share a time or model an earlier fill.
export function playbackFrames({ bars, events }: ScalpRunView) {
  const frames: PlaybackFrame[] = [];
  let barCount = 0;
  let eventCount = 0;
  while (barCount < bars.length || eventCount < events.length) {
    const close = barCount < bars.length ? Date.parse(bars[barCount].start) + 60_000 : Infinity;
    const event = eventCount < events.length ? Date.parse(events[eventCount].observedAt ?? events[eventCount].at) : Infinity;
    if (close <= event) barCount++;
    else eventCount++;
    frames.push({ at: Math.max(Math.min(close, event), frames.at(-1)?.at ?? 0), barCount, eventCount });
  }
  return frames;
}

export function visibleRun(view: ScalpRunView, frame?: PlaybackFrame) {
  const events = view.events.slice(0, frame?.eventCount);
  const bars = view.bars.slice(0, frame?.barCount);
  const trades = events.filter(e => e.kind === 'entry' || e.kind === 'exit');
  const last = trades.at(-1);
  const open = last?.kind === 'entry' ? last : undefined;
  const entries = trades.filter(e => e.kind === 'entry').length;
  const exits = trades.filter(e => e.kind === 'exit');
  const points = exits.reduce((total, e) => total + (e.points ?? 0), 0);
  const known = (field: 'gross' | 'net') => exits.reduce<number | null>((subtotal, e) =>
    e[field] == null ? subtotal : (subtotal ?? 0) + e[field], null);
  const cash = events.findLast(e => e.cash != null)?.cash;
  return { bars, events, open, entries, points, cash, knownGross: known('gross'), knownNet: known('net') };
}
