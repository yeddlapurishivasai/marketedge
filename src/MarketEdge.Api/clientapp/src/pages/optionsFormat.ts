export const format = (value: number | null | undefined, digits = 2) => value == null || !Number.isFinite(value)
  ? '—' : value.toLocaleString('en-IN', { maximumFractionDigits: digits });
export const percent = (value: number | null | undefined) => value == null ? '—' : `${format(value)}%`;
export const money = (value: number | null | undefined) => value == null ? '—' : `₹${format(value)}`;
export const instant = (value?: string | null) => value && Number.isFinite(Date.parse(value))
  ? new Date(value).toLocaleString('en-IN', { timeZone: 'Asia/Kolkata', dateStyle: 'medium', timeStyle: 'medium' }) + ' IST'
  : 'Unavailable';
export const day = (value?: string | null) => value && Number.isFinite(Date.parse(value))
  ? new Date(value).toLocaleDateString('en-IN', { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'Asia/Kolkata' })
  : 'Unavailable';
