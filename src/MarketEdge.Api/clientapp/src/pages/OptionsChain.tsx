import { useState } from 'react';
import type { AnalysisMarket, MarketInputQuote, OptionChainResult } from '../optionsApi';
import OptionsGreeks from './OptionsGreeks';
import { format, percent, instant, day } from './optionsFormat';

const labels = { '5m': '5 minutes', '1D': '1 day', '1W': '1 week' };

function MarketInput({ title, quote, oil = false }: { title: string; quote: MarketInputQuote | null; oil?: boolean }) {
  const change = quote?.changePct;
  const price = (value: number | null) => value == null ? '—' : oil ? `₹${format(value)}` : `${format(value)}%`;
  return <article className="market-input">
    <h4>{title}</h4>
    {quote ? <>
      <div className="market-input-value">
        <strong>{price(quote.lastPrice)}{oil && ' / barrel'}</strong>
        {change != null && <span>{change > 0 ? '+' : ''}{format(change)}% vs previous close</span>}
      </div>
      <dl>
        <div><dt>Previous close</dt><dd>{price(quote.previousClose)}</dd></div>
        <div><dt>Open</dt><dd>{price(quote.open)}</dd></div>
        <div><dt>Low</dt><dd>{price(quote.low)}</dd></div>
        <div><dt>High</dt><dd>{price(quote.high)}</dd></div>
      </dl>
      <small>{quote.expiry ? `${quote.instrument} · Expires ${day(quote.expiry)}` : 'NIFTY-derived · 30-day expected volatility, annualised'}</small>
      <small>{quote.delayed ? 'Dated reference' : 'Quote'} · {instant(quote.observedAt)}</small>
    </> : <p className="options-muted">Unavailable from Zerodha</p>}
  </article>;
}

function Derivatives({ market, expiry }: { market: AnalysisMarket; expiry: string }) {
  const metrics = market.derivatives ?? [];
  const item = metrics.find(x => x.expiry === expiry);
  const slot = market.slots?.find(x => x.expiry === expiry);
  return <>
    <h3>Derivatives · {day(expiry)}</h3>
    {item ? <article className="market-input">
      <div className="market-input-value">
        <strong>ATM {format(item.atmStrike)}</strong>
        <span>Forward {format(item.forward)}</span>
        {slot && <span>{slot.sessions ?? '—'} sessions to {instant(slot.targetAt)}</span>}
      </div>
      <dl className="options-metrics">
        <div><dt>CE / PE premium</dt><dd>{format(item.call?.premium)} / {format(item.put?.premium)}</dd></div>
        <div><dt>Straddle</dt><dd>{format(item.straddle)}</dd></div>
        <div><dt>CE − PE</dt><dd>{format(item.premiumDifference)}</dd></div>
        <div><dt>ATM IV</dt><dd>{percent(item.atmIvPct)}</dd></div>
        <div><dt>Implied move</dt><dd>{format(item.impliedMove)} pts · {percent(item.impliedMovePct)}</dd></div>
        <div><dt>25Δ skew · PE − CE</dt><dd>{format(item.skewIvPoints)} IV pts</dd></div>
        <div><dt>25Δ wings · PE − CE</dt><dd>{format(item.wingPriceDifference)} pts</dd></div>
        <div><dt>Futures − spot</dt><dd>{format(item.basisPoints)} pts</dd></div>
      </dl>
      <p>{item.futureSymbol ? `${item.futureSymbol} · ${day(item.futureExpiry)} · ${format(item.futurePrice)} pts` : 'Futures unavailable'}</p>
      <small>Oldest derivative observation: {instant(item.observedAt)} · {item.priceBasis}</small>
      {item.limitation && <p className="options-muted">{item.limitation}</p>}
      <details className="options-methodology">
        <summary>ATM Greeks &amp; pricing</summary>
        <OptionsGreeks labels={['ATM CE', 'ATM PE']} legs={[item.call, item.put]} />
        <small>European model. Implied move uses spot × annualised IV × √(days / 365). The straddle is a premium, not a probability interval.</small>
      </details>
    </article> : <p className="options-muted">Derivatives unavailable for this expiry.</p>}
    {metrics.length > 0 && <dl className="options-term" aria-label="ATM IV term structure">
      {metrics.map(term => <div key={term.expiry}><dt>{day(term.expiry)}</dt><dd>IV {percent(term.atmIvPct)}</dd></div>)}
    </dl>}
  </>;
}

export default function OptionsChain({ result }: { result: OptionChainResult }) {
  const [selected, setSelected] = useState('');
  const market = result.market;
  const data = market?.levels ?? result.levels;
  if (!data) return <p className="options-error" role="alert">Zerodha did not return levels.</p>;
  const expiries = data.expiries ?? [];
  const dates = [...new Set([...expiries, ...market?.derivatives ?? []].map(x => x.expiry))].sort();
  const date = dates.includes(selected) ? selected : expiries.find(x => x.nearest)?.expiry ?? dates[0];
  const expiry = expiries.find(x => x.expiry === date);
  const stats = market?.statistics;
  const warnings = [...new Set([...(data.warnings ?? []), ...(market?.warnings ?? [])])];
  return <section className="options-chain" aria-labelledby="chain-title">
    <h3 id="chain-title">Support, resistance &amp; market context</h3>
    <div className="options-section-heading">
      <div>
        <strong>{result.indexCode} · {data.fromDailyClose ? 'Daily close' : 'Spot'} {format(data.spot)}</strong>
        <small>{data.basis === 'live' ? 'Market-hours quote' : 'Last-session reference'} · {instant(data.spotObservedAt)}</small>
      </div>
      {date && <div className="options-selectors"><label>Option expiry
        <select value={date} onChange={event => setSelected(event.target.value)}>
          {dates.map(value => {
            const row = expiries.find(x => x.expiry === value);
            return <option key={value} value={value}>
              {day(value)}{row?.nearest && ' · Nearest'}{row?.monthly && ' · Monthly'}
            </option>;
          })}
        </select>
      </label></div>}
    </div>
    {warnings.length > 0 && <ul className="options-data-warnings">{warnings.map(item => <li key={item}>{item}</li>)}</ul>}
    {stats && <dl className="options-term" aria-label="Market statistics">
      <div><dt>ATR (14)</dt><dd>{format(stats.atr14)} pts</dd></div>
      <div><dt>Realised volatility</dt><dd>{percent(stats.realisedVolPct)}</dd></div>
      <div><dt>Opening gap</dt><dd>{percent(stats.gapPct)}</dd></div>
      <div><dt>Opening range</dt><dd>{format(stats.openingLow)} – {format(stats.openingHigh)}</dd></div>
      <div><dt>Intraday change</dt><dd>{percent(stats.intradayChangePct)}</dd></div>
    </dl>}
    {market && date && <Derivatives market={market} expiry={date} />}
    <div className="chain-options">
      <div>
        <h3>OI support &amp; resistance</h3>
        <dl className="chain-levels">
          <div><dt>Put support</dt><dd>{format(expiry?.support)}</dd><small>Below spot</small></div>
          <div><dt>Call resistance</dt><dd>{format(expiry?.resistance)}</dd><small>Above spot</small></div>
        </dl>
      </div>
      <div>
        <h3>OI peaks · all strikes</h3>
        <dl className="chain-levels">
          <div><dt>Highest put OI</dt><dd>{format(expiry?.highestPutOi?.openInterest)}</dd>
            <small>Strike {format(expiry?.highestPutOi?.strike)}</small></div>
          <div><dt>Highest call OI</dt><dd>{format(expiry?.highestCallOi?.openInterest)}</dd>
            <small>Strike {format(expiry?.highestCallOi?.strike)}</small></div>
        </dl>
      </div>
    </div>
    <h3>Chart support &amp; resistance</h3>
    <div className="options-table-scroll">
      <table className="options-pe-observations chart-levels" aria-label="Chart levels by timeframe">
        <thead><tr><th scope="col">Timeframe</th><th scope="col">Support</th>
          <th scope="col">Resistance</th><th scope="col">Last completed bar</th></tr></thead>
        <tbody>{data.charts?.map(chart => <tr key={chart.timeframe}>
          <th scope="row">{labels[chart.timeframe]}</th>
          <td>{format(chart.support)}</td><td>{format(chart.resistance)}</td>
          <td>{chart.lastBarAt ? chart.timeframe === '5m' ? instant(chart.lastBarAt) : day(chart.lastBarAt) : '—'}</td>
        </tr>)}</tbody>
      </table>
    </div>
    <p className="options-provenance">Expiry affects OI and derivatives only. Chart levels use completed candles. A dash means no usable level or data.</p>
    <h3>Volatility &amp; crude oil</h3>
    <div className="chain-options">
      <MarketInput title="India VIX" quote={data.indiaVix} />
      <MarketInput title="MCX crude oil" quote={data.crudeOil} oil />
    </div>
    <p className="options-provenance">NSE and MCX trade at different hours. Compare the quote times before interpreting moves.</p>
  </section>;
}
