import type { OptionGreeks, OptionMetric } from '../optionsApi';
import { format, percent } from './optionsFormat';

export default function OptionsGreeks({ labels, legs, net }: {
  labels: string[]; legs: (OptionMetric | null)[]; net?: OptionGreeks;
}) {
  const row = (label: string, greeks?: OptionGreeks | null, leg?: OptionMetric | null) =>
    <tr key={label}>
      <th scope="row">{label}</th><td>{format(leg?.premium)}</td><td>{percent(leg?.ivPct)}</td>
      <td>{format(greeks?.delta, 4)}</td><td>{format(greeks?.gamma, 7)}</td><td>{format(greeks?.theta, 4)}</td>
      <td>{format(greeks?.vega, 4)}</td><td>{format(greeks?.rho, 4)}</td>
    </tr>;
  return <>
    <div className="options-table-scroll" role="region" aria-label="Option sensitivities" tabIndex={0}>
      <table className="options-pe-observations chart-levels">
        <thead><tr>{['Contract', 'Premium', 'IV', 'Delta', 'Gamma', 'Theta', 'Vega', 'Rho'].map(title =>
          <th key={title} scope="col">{title}</th>)}</tr></thead>
        <tbody>{labels.map((label, i) => row(label, legs[i]?.greeks, legs[i]))}
          {net && row('Signed net / lot', net)}</tbody>
      </table>
    </div>
    <small>Per unit: spot delta / point, gamma / point², theta / calendar day, vega and rho / percentage point.
      {net && ' Net includes position signs and lot size.'}</small>
  </>;
}
