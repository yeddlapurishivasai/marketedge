import { useContext, useEffect, useRef } from 'react';
import { CandlestickSeries, ColorType, createChart, createSeriesMarkers, LineSeries, LineStyle,
  type SeriesMarker, type Time, type UTCTimestamp } from 'lightweight-charts';
import type { Market } from '../api';
import type { MinuteBar, ScalpEvent } from '../portfoliosApi';
import { exchangeTime, exchangeZone } from '../scalpingDisplay';
import { ThemeContext } from '../theme';

const stamp = (at: string) => Math.floor(Date.parse(at) / 1000) as UTCTimestamp;

function sessionChart(container: HTMLDivElement, market: Market, dark: boolean) {
  const format = (time: Time) => exchangeTime(market, Number(time) * 1000).slice(0, 5);
  const grid = dark ? '#303841' : '#edf0f3';
  const up = dark ? '#6de2b1' : '#087352';
  const down = dark ? '#ff9aab' : '#ad3047';
  const accent = dark ? '#7ab4ff' : '#2563a0';
  const chart = createChart(container, {
    autoSize: true,
    layout: { background: { type: ColorType.Solid, color: 'transparent' }, textColor: dark ? '#cbd5e1' : '#334155' },
    grid: { vertLines: { color: grid }, horzLines: { color: grid } },
    timeScale: { timeVisible: true, secondsVisible: false, tickMarkFormatter: format, minBarSpacing: 0.25 },
    localization: { timeFormatter: format },
    rightPriceScale: { scaleMargins: { top: 0.18, bottom: 0.18 } },
  });
  const candles = chart.addSeries(CandlestickSeries, {
    upColor: up, downColor: down, wickUpColor: up, wickDownColor: down, borderVisible: false,
  });
  const markers = createSeriesMarkers(candles, []);
  const addLevel = (color: string) => chart.addSeries(LineSeries, {
    color, lineStyle: LineStyle.Dashed, lineWidth: 2, lastValueVisible: false, priceLineVisible: false,
    crosshairMarkerVisible: false,
  });
  const legs: { stop: ReturnType<typeof addLevel>; target: ReturnType<typeof addLevel> }[] = [];
  let count = 0;
  function paint(bars: MinuteBar[], events: ScalpEvent[]) {
    const data = bars.map(({ start, ...bar }) => ({ ...bar, time: stamp(start) }));
    candles.setData(data);
    const pins: SeriesMarker<Time>[] = [];
    const levels: { start: number; end: number; event: ScalpEvent }[] = [];
    for (const event of events) {
      const entry = event.kind === 'entry';
      const exit = event.kind === 'exit';
      if (!entry && !exit && event.kind !== 'review' && event.kind !== 'setup') continue;
      // Reviews and exits refer to the just-closed bar; a modeled entry refers to its open.
      const at = stamp(event.at);
      const index = data.findLastIndex(bar => entry ? bar.time <= at : bar.time < at);
      if (index < 0) continue;
      const below = entry ? event.side === 'CALL' : exit && event.side === 'PUT';
      pins.push({
        time: data[index].time, position: below ? 'belowBar' : 'aboveBar',
        shape: entry ? below ? 'arrowUp' : 'arrowDown' : exit ? 'square' : 'circle',
        color: entry ? up : exit ? down : accent,
        text: entry ? event.side ?? 'In' : exit ? 'Exit' : event.notReviewed ? 'Not reviewed' : '',
      });
      if (entry) levels.push({ start: index, end: data.length - 1, event });
      const held = levels.at(-1);
      if (exit && held) held.end = Math.max(held.start, index);
    }
    markers.setMarkers(pins.sort((a, b) => Number(a.time) - Number(b.time)));
    // Separate segments avoid drawing a line between unrelated trades during flat periods.
    while (legs.length < levels.length) legs.push({ stop: addLevel(down), target: addLevel(up) });
    legs.forEach((leg, i) => {
      const range = levels[i];
      for (const key of ['stop', 'target'] as const) {
        const value = range?.event[key];
        const single = range?.start === range?.end;
        leg[key].applyOptions({ pointMarkersVisible: single, pointMarkersRadius: 3 });
        leg[key].setData(value == null ? [] : (single ? [range.start] : [range.start, range.end])
          .map(index => ({ time: data[index].time, value })));
      }
    });
    if (count !== bars.length) chart.timeScale().fitContent();
    count = bars.length;
  }
  return { paint, remove: () => chart.remove() };
}

export function ScalpChart({ market, bars, events }: { market: Market; bars: MinuteBar[]; events: ScalpEvent[] }) {
  const { theme } = useContext(ThemeContext);
  const container = useRef<HTMLDivElement>(null);
  const chart = useRef<ReturnType<typeof sessionChart>>(null);
  useEffect(() => {
    if (!container.current) return;
    const instance = sessionChart(container.current, market, theme === 'dark');
    chart.current = instance;
    return () => { instance.remove(); chart.current = null; };
  }, [market, theme]);
  useEffect(() => chart.current?.paint(bars, events), [bars, events, market, theme]);
  const last = bars.at(-1);
  return <figure className="scalp-chart">
    <figcaption>
      <strong>1 min · {exchangeZone[market]}</strong>
      <span>● Setup review</span><span>↑↓ Entry</span><span>■ Exit</span>
      <span className="portfolio-pnl is-loss">┄ Stop</span><span className="portfolio-pnl is-gain">┄ Target</span>
    </figcaption>
    <div ref={container} role="img" aria-label="One-minute candles. Decisions and price levels in the timeline below." />
    {last && <p>Last candle · {exchangeTime(market, last.start)} · Open {last.open} · High {last.high} · Low {last.low} · Close {last.close}</p>}
  </figure>;
}
