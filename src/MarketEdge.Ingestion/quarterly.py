"""Dated reported financials, kept separate from latest-snapshot/forecast slots."""
from dataclasses import dataclass
from datetime import date, datetime, timezone
import math


@dataclass(frozen=True)
class Quarter:
    quarter_end: date
    reporting_basis: str
    revenue: float | None = None
    operating_profit: float | None = None
    net_profit: float | None = None
    eps: float | None = None
    reported_at: date | None = None
    source: str = "screener"
    source_url: str = ""
    captured_at: datetime | None = None

    def valid(self) -> bool:
        d = self.quarter_end
        values = (self.revenue, self.operating_profit, self.net_profit, self.eps)
        return (
            self.reporting_basis in {"consolidated", "standalone"}
            and isinstance(d, date)
            and (d.month, d.day) in {(3, 31), (6, 30), (9, 30), (12, 31)}
            and d <= date.today()
            and bool(self.source_url)
            and any(v is not None for v in values[:3])
            and all(v is None or math.isfinite(v) for v in values)
        )


def statement_quarters(stmt, symbol: str) -> list[Quarter]:
    """Yahoo fallback only when the statement explicitly supplies basis/currency.

    The usual Yahoo DataFrame has neither consolidation metadata nor currency. Do
    not infer those from exchange, ticker suffix, event EPS or another provider.
    """
    attrs = getattr(stmt, "attrs", {})
    basis = attrs.get("reporting_basis")
    if basis not in {"consolidated", "standalone"} or attrs.get("currency") != "INR":
        return []
    if attrs.get("period_type") != "quarterly":
        return []

    def value(labels, column):
        for label in labels:
            if label in stmt.index:
                try:
                    number = float(stmt.at[label, column])
                    if math.isfinite(number):
                        return number
                except (TypeError, ValueError):
                    pass
        return None

    captured = datetime.now(timezone.utc).replace(tzinfo=None)
    out = []
    for column in stmt.columns:
        end = column.date() if hasattr(column, "date") else column
        if not isinstance(end, date):
            continue
        row = Quarter(
            quarter_end=end, reporting_basis=basis,
            revenue=value(["Total Revenue", "Operating Revenue"], column),
            operating_profit=value(["Operating Income", "Operating Income Or Loss"], column),
            net_profit=value(["Net Income", "Net Income Common Stockholders"], column),
            eps=value(["Diluted EPS", "Basic EPS"], column),
            source="yfinance",
            source_url=f"https://finance.yahoo.com/quote/{symbol}.NS/financials/",
            captured_at=captured,
        )
        if row.valid():
            out.append(row)
    return out
