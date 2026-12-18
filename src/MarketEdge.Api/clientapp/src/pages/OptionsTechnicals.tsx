import { useEffect, useState } from 'react';
import { CartesianGrid, Legend, Line, LineChart, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import { LoaderCircle } from 'lucide-react';
import { fetchIndexTechnicals } from '../optionsApi';
import type { IndexCode, IndexTechnicals } from '../optionsApi';

const ratio = (value: number | null) => value == null || !Number.isFinite(value) || value <= 0
  ? 'Unavailable' : `${value.toLocaleString('en-IN', { maximumFractionDigits: 2 })}x`;
const level = (value: number | null) => value == null || !Number.isFinite(value) || value <= 0
  ? 'Unavailable' : `${value.toLocaleString('en-IN', { maximumFractionDigits: 2 })} pts`;
const day = (value: string | null) => value
  ? new Date(`${value}T00:00:00Z`).toLocaleDateString('en-IN', { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC' })
  : 'Unavailable';
function checkedTime(value: string | null) {
  if (!value) return 'Unavailable';
  return `${new Date(value).toLocaleString('en-IN', { timeZone: 'Asia/Kolkata', dateStyle: 'medium', timeStyle: 'short' })} IST`;
}
function safeSource(value: string | null) {
  if (!value) return null;
  try {
    const url = new URL(value);
    return url.protocol === 'https:' && !url.username && !url.password ? url.href : null;
  } catch { return null; }
}

export default function OptionsTechnicals({ indexCode, visible = true }: { indexCode: IndexCode; visible?: boolean }) {
  const [revision, setRevision] = useState(0);
  const key = `${indexCode}:${revision}`;
  const [result, setResult] = useState<{ key: string; data: IndexTechnicals } | null>(null);
  const [error, setError] = useState<{ key: string; message: string } | null>(null);
  const data = result?.key === key ? result.data : null;
  const failure = error?.key === key ? error.message : null;
  const loading = !data && !failure;
  useEffect(() => {
    let active = true;
    fetchIndexTechnicals(indexCode).then(data => {
      if (active) { setResult({ key, data }); setError(null); }
    }).catch(error => {
      if (active) setError({ key, message: error instanceof Error ? error.message : 'P/E history could not be loaded. Please retry.' });
    });
    return () => { active = false; };
  }, [indexCode, key]);
  const source = safeSource(data?.sourceUrl ?? null);
  const chart = data?.points.map(point => ({ ...point, at: Date.parse(`${point.date}T00:00:00Z`) })) ?? [];
  const validPe = chart.filter(point => point.pe != null).length;
  const validClose = chart.filter(point => point.close != null).length;
  return <section className="options-valuation" aria-labelledby="options-valuation-heading">
    <div className="options-section-heading">
      <div><h3 id="options-valuation-heading">P/E and index closing level</h3><p className="options-pe-subtitle">{indexCode} · all recorded history</p></div>
    </div>
    {loading && <p className="options-loading" role="status"><LoaderCircle size={16} className="options-spin" aria-hidden="true" /> Loading index P/E...</p>}
    {failure && <div className="options-error" role="alert">{failure}
      <button className="btn btn-secondary" type="button" onClick={() => setRevision(value => value + 1)}>Retry P/E history</button>
    </div>}
    {data && <>
      <div className="options-pe-card">
        <div><h3>Reported index P/E</h3><strong className="options-pe-value">{ratio(data.latestPe)}</strong>
          <small>As of {day(data.asOf)}</small></div>
        <div><h3>Index closing level</h3><strong className="options-pe-value">{level(data.latestClose)}</strong>
          <small>Same reported session: {day(data.asOf)}</small></div>
        <div className="options-pe-provenance">
          <span>{indexCode === 'NIFTY50' ? 'NSE' : 'BSE'} published index valuation</span>
          <small>Last successful check: {checkedTime(data.lastCheckedAt)}</small>
          <small>Available history begins {day(data.historyFrom)}</small>
          {source && <a href={source} target="_blank" rel="noopener noreferrer">Official source</a>}
        </div>
      </div>
      {data.warnings.length > 0 && <ul className="options-data-warnings" aria-label="P/E data status">
        {data.warnings.map(warning => <li key={warning}>{warning}</li>)}
      </ul>}
      {data.lastError && <p className="options-error" role="alert">{data.lastError}</p>}
      {validPe > 0 || validClose > 0 ? <div className="options-pe-chart" role="region" aria-label={`${indexCode} P/E and index closing level chart`}>
        <div className="options-chart-axis-labels"><span>Left: P/E (x)</span><span>Right: close (pts)</span></div>
        <div className="options-comparison-plot">
        {visible && <ResponsiveContainer width="100%" height="100%">
          <LineChart data={chart} margin={{ top: 8, right: 8, bottom: 8, left: 0 }} accessibilityLayer>
            <CartesianGrid strokeDasharray="3 3" stroke="var(--border)" />
            <XAxis type="number" dataKey="at" scale="time"
              domain={[Date.parse(`${data.from}T00:00:00Z`), Date.parse(`${data.to}T00:00:00Z`)]}
              tickFormatter={value => new Date(value).toLocaleDateString('en-IN', { day: 'numeric', month: 'short', timeZone: 'UTC' })}
              stroke="var(--text-secondary)" tick={{ fontSize: 11 }} minTickGap={32} />
            <YAxis yAxisId="pe" domain={['auto', 'auto']} stroke="var(--primary)" tick={{ fontSize: 11 }} width={46} />
            <YAxis yAxisId="close" orientation="right" domain={['auto', 'auto']} stroke="var(--text-secondary)"
              tick={{ fontSize: 11 }} width={64} tickFormatter={value => Number(value).toLocaleString('en-IN', { maximumFractionDigits: 0 })} />
            <Tooltip contentStyle={{ background: 'var(--surface)', border: '1px solid var(--border)', borderRadius: 8 }}
              labelFormatter={value => new Date(Number(value)).toLocaleDateString('en-IN', { dateStyle: 'medium', timeZone: 'UTC' })}
              formatter={(value, name) => name === 'Index close'
                ? level(typeof value === 'number' ? value : null) : ratio(typeof value === 'number' ? value : null)} />
            <Legend wrapperStyle={{ fontSize: 12 }} />
            <Line yAxisId="pe" type="linear" dataKey="pe" name="Index P/E" stroke="var(--primary)" strokeWidth={2}
              dot={validPe === 1 ? { r: 4 } : false} connectNulls={false} isAnimationActive={false} />
            <Line yAxisId="close" type="linear" dataKey="close" name="Index close" stroke="var(--text-secondary)"
              strokeDasharray="5 3" strokeWidth={2} dot={validClose === 1 ? { r: 4 } : false}
              connectNulls={false} isAnimationActive={false} />
          </LineChart>
        </ResponsiveContainer>}
        </div>
      </div> : <p className="options-muted">No published P/E or index closing levels are available.</p>}
      <p className="options-provenance">P/E and index close come from the same dated official archive, not averages of company P/Es.
        Separate axes have different scales; co-movement does not establish predictive power. Missing values are not filled.
        The weekday 20:00 IST job preserves revisions and their capture times. Later backfills were not known on their trading dates.</p>
      {data.points.length > 0 && <details className="options-methodology">
        <summary>View recorded observations ({data.points.length})</summary>
        <div className="options-table-scroll" tabIndex={0} role="region" aria-label="Recorded P/E and index closing levels">
          <table className="options-pe-observations">
            <thead><tr><th scope="col">Trading date</th><th scope="col">Index P/E</th><th scope="col">Index close</th><th scope="col">Captured at</th></tr></thead>
            <tbody>{data.points.map(point => <tr key={point.date}><th scope="row">{day(point.date)}</th>
              <td>{ratio(point.pe)}{point.unavailableReason && <small>{point.unavailableReason}</small>}</td>
              <td>{level(point.close)}</td><td>{checkedTime(point.capturedAt)}</td></tr>)}</tbody>
          </table>
        </div>
      </details>}
    </>}
  </section>;
}
