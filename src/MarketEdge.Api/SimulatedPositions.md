# Managing existing simulated positions

The owner UI can close a simulated lot via
`POST /api/portfolios/{id}/positions/{positionId}/close-simulated` using
`{requestId,price,observedAt,source}`. Keep the UUID and entire payload for
retries. Use `source: "simulated"` and an observation with an explicit UTC
offset no older than 15 minutes. Only options may close at zero. No broker
order is placed. Reusing the same request ID with changed terms conflicts.

## Accounting and display

- Both sides reserve **100% of entry notional** (`price × quantity × contractMultiplier`) from available cash. No generic fees, sale proceeds for opening shorts, borrowing, variation margin, dividends, exercise, expiry processing or partial closes. The same symbol can have independent lots.
- Long settlement returns `exitPrice × quantity × contractMultiplier`. Short settlement is **signed**: `reservedNotional + (entryPrice − exitPrice) × quantity × contractMultiplier`. Opening collateral is not a loss cap. A negative settlement debits cash even if the remaining cash or equity becomes negative. New entries require sufficient cash; deposits may pay down a deficit in installments. A zero-delta settlement still records the fill and ledger event.
- Example: two option contracts with multiplier 100 and entry 3.75 reserve 750. A long returns 900 on close at 4.50, for +150. A short with the same terms returns 600 (−150); at an exit of 8 the true loss is 850, so the settlement **debits another 100** in addition to the reserved 750.
- Each position row retains `ticker` as the display symbol and includes `origin`, `instrumentType`, `direction`, `contractMultiplier`, `entryCost`, `marketValue` (signed cash value at the last recorded price) and `unrealizedPnl` (open only). Equity is available cash plus open marked values, not the sum of unsigned market exposures. Marks change only when explicitly recorded; they are not live marks. For generic longs, initial/open risk is the entry notional; for shorts `initialRiskAmount` and active `openRiskAmount` are null (**unbounded**, not zero). Summary `totalOpenRiskAmount` measures **Swing stop risk only**; `agentReservedCapital` measures collateral held for open generic lots, not their risk, and `hasUnboundedOpenRisk` flags open shorts. Generic positions have no stop (`initialStop`/`currentStop` are zero).
- `origin:"swing"` identifies old positions, which default to stock/long/1 and keep the existing monitor, stops, queued owner close and fee accounting. `origin:"agent"` positions never match the Swing watchlist or monitor, even with an identical symbol. Owner void cancels an open lot, refunds its original entry cost once and records no realized P&L; it is not an exit fill.
