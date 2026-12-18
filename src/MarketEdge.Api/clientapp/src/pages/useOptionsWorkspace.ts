import { useEffect, useRef, useState } from 'react';
import { refreshOptionChain, runIndexAnalysis } from '../optionsApi';
import type { AnalysisReceipt, IndexCode, OptionChainResult, PredictionOutput, ReferenceAnalytics, SlotId } from '../optionsApi';

interface Forecast {
  output: PredictionOutput;
  analytics: ReferenceAnalytics | null;
  receipt: AnalysisReceipt;
}

export interface SlotRun {
  pending?: boolean;
  error?: string;
  ai?: Forecast;
  calculated?: Forecast;
  replayed?: boolean;
}

export interface IndexWorkspace {
  result?: OptionChainResult;
  captureOrder?: number;
  previousExpiries?: Partial<Record<SlotId, string>>;
  marketError?: string;
  attemptOrder?: number;
  refreshing?: boolean;
  runs?: Partial<Record<SlotId, SlotRun>>;
}

function withCapture(state: IndexWorkspace, result: OptionChainResult, order: number): IndexWorkspace {
  const cutoff = (item: OptionChainResult) => Date.parse(item.market?.cutoff ?? item.levels?.spotObservedAt ?? '');
  if (state.result && (cutoff(result) < cutoff(state.result)
    || (cutoff(result) === cutoff(state.result) && order < (state.captureOrder ?? 0)))) return state;

  const previousExpiries = { ...state.previousExpiries };
  for (const slot of result.market?.slots ?? []) {
    const old = state.result?.market?.slots?.find(item => item.id === slot.id);
    if (old?.expiry && slot.expiry && old.expiry !== slot.expiry) previousExpiries[slot.id] = old.expiry;
  }
  return { ...state, result, captureOrder: order, previousExpiries };
}

export default function useOptionsWorkspace(indexCode: IndexCode, session: string, disconnected: () => void) {
  const [workspace, setWorkspace] = useState<{ session: string; indices: Partial<Record<IndexCode, IndexWorkspace>> }>({
    session, indices: {},
  });
  const requests = useRef(new Map<string, AbortController>());
  const sequence = useRef(0);
  if (workspace.session !== session) setWorkspace({ session, indices: {} });
  useEffect(() => {
    const active = requests.current;
    return () => {
      active.forEach(controller => controller.abort());
      active.clear();
    };
  }, [session]);

  const current = workspace.indices[indexCode] ?? {};
  function update(change: (state: IndexWorkspace) => IndexWorkspace) {
    setWorkspace(previous => previous.session !== session ? previous : {
      session, indices: { ...previous.indices, [indexCode]: change(previous.indices[indexCode] ?? {}) },
    });
  }

  async function fetchMarket(slot?: SlotId) {
    const key = `${indexCode}:${slot ?? 'market'}`;
    if (!session || requests.current.has(key)) return;
    const controller = new AbortController();
    const { signal } = controller;
    requests.current.set(key, controller);
    const order = ++sequence.current;
    update(state => slot ? {
      ...state, runs: { ...state.runs, [slot]: { ...state.runs?.[slot], pending: true, error: '' } },
    } : { ...state, refreshing: true });

    let capture: OptionChainResult | undefined;
    let analysis: Awaited<ReturnType<typeof runIndexAnalysis>> | undefined;
    let error = '';
    try {
      if (slot) {
        const expiry = current.result?.market?.slots?.find(item => item.id === slot)?.expiry;
        analysis = await runIndexAnalysis(indexCode, slot, crypto.randomUUID(), expiry ?? undefined, signal);
        if (signal.aborted) return;
        if (analysis.disconnected) { disconnected(); return; }
        const { market, prediction } = analysis;
        if (market?.levels) capture = { status: 'completed', indexCode, levels: market.levels, market };
        if (prediction && (prediction.indexCode !== indexCode || prediction.slot !== slot)) {
          analysis = undefined;
          throw new Error('The response did not match this index and expiry slot.');
        }
        error = analysis.error || (!prediction ? 'No forecast was available for this run.' : '');
      } else {
        const response = await refreshOptionChain(indexCode, signal);
        if (signal.aborted) return;
        if (response.status === 'disconnected') { disconnected(); return; }
        if (response.indexCode !== indexCode || !(response.market?.levels || response.levels)) {
          throw new Error('Zerodha did not return levels for this index.');
        }
        capture = response;
      }
    } catch (reason) {
      error = reason instanceof Error ? reason.message : 'Could not fetch data. Please retry.';
    } finally {
      if (requests.current.get(key) === controller) requests.current.delete(key);
    }
    if (signal.aborted) return;
    update(state => {
      let next = capture ? withCapture(state, capture, order) : state;
      if (order >= (state.attemptOrder ?? 0) && !analysis?.replayed) {
        next = { ...next, attemptOrder: order, marketError: capture ? '' : error };
      }
      if (!slot) return { ...next, refreshing: false };
      const run: SlotRun = { ...state.runs?.[slot], pending: false, error };
      if (analysis?.prediction) {
        const forecast = { output: analysis.prediction, analytics: analysis.analytics, receipt: analysis.receipt };
        run.replayed = analysis.replayed;
        if (forecast.output.source === 'ai') {
          run.ai = forecast;
          run.calculated = undefined;
        } else run.calculated = forecast;
      }
      return { ...next, runs: { ...next.runs, [slot]: run } };
    });
  }
  return { current, fetchMarket };
}
