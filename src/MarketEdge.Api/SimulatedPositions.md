# Recording paper positions

`POST /api/portfolios/{id}/agent/position-actions` accepts a flat JSON object. The `action` tag selects the exact required fields. Unknown, duplicate and action-inappropriate fields are rejected. There is no portfolio override in the body. The caller supplies simulated marks and fills in portfolio currency; the API does not retrieve or verify a market quote, place a broker order, require an exchange session, or manage margin.

| Action | Required portfolio grant | Result |
|---|---|---|
| `list` | `canReadPositions` | `{portfolioId,currency,cash,positions}` with **all open lots**, including legacy Swing lots. The body is exactly `{"action":"list"}`. |
| `entry` | `canOpenPositions` | Create an agent-origin lot. |
| `update` | `canUpdatePositions` | Mark an open agent lot without changing entry, quantity, cash, fills or realized P&L. Returns `{portfolioId,positionId,requestId,status:"updated",price,observedAt}`. |
| `close` | `canClosePositions` | Settle an open agent lot in full. |

The agent route requires an authenticated Entra **application** token with `Portfolio.Execute` and the indicated grant for that principal's directory object ID and portfolio in the token tenant. The four grants are independent: write does not imply read. Legacy `canPlan`/`canExecute` grant none of them. `PUT /api/portfolios/{id}/grants/{principalId}` replaces all six flags; omitted flags are false. For example, `{"canReadPositions":true,"canUpdatePositions":true}` allows listing and marking but not opening, closing, planning or ticking.

**Open body** (example only; use a fresh timestamp):

```json
{"action":"entry","requestId":"95445e78-822e-40be-8914-c90e7019ea9e","symbol":"EXAMPLE JUN 100 CALL","instrumentType":"option","direction":"long","quantity":2,"contractMultiplier":100,"price":3.75,"observedAt":"2026-11-29T04:30:01Z","source":"simulated"}
```

**Mark / close body:** use `action:"update"` to mark or `action:"close"` to settle.

```json
{"action":"close","positionId":"007c99e4-9549-46d4-b40a-28fc78ea6db5","requestId":"4a380be4-9019-4edd-b18a-69747c04625e","price":4.50,"observedAt":"2026-11-29T04:39:10Z","source":"simulated"}
```

Entry and close return `{portfolioId,positionId,requestId,status,cashDelta,realizedPnl}`. The owner UI can also close directly via `POST /api/portfolios/{id}/positions/{positionId}/close-simulated` using `{requestId,price,observedAt,source}`. Keep the UUID and **entire payload** for retries; successful writes return the original receipt even after later marks or close. Within a portfolio, reusing a request ID for different trade terms, observation, principal, action or position conflicts. Missing grants or out-of-scope resources yield 404; invalid prices/terms yield 400; insufficient cash, changed payload, an older or contradictory same-time mark, closed positions or exceeded capacity yield 409.

Symbols are free-form (1–80 UTF-16 code units, printable, trimmed), not ticker-table references. `instrumentType` is `stock`, `option` or `future`; `direction` is `long` or `short`. Quantity and contract multiplier are positive integers up to 1,000,000 each. Stocks use multiplier 1. Prices are per underlying unit, positive, at most 1 billion with at most six fractional decimals. **Only option updates and closes may use explicit `price: 0`**, for example to record worthless expiry. The server checks the stored instrument type. `observedAt` must include `Z` or a numeric UTC offset, not be in the future or older than 15 minutes on first acceptance, and not precede the latest recorded observation. `source` must be exactly `simulated`. The service allows up to 100 simultaneous agent lots per portfolio and caps entry notional at 1 trillion.

## Accounting and display

- Both sides reserve **100% of entry notional** (`price × quantity × contractMultiplier`) from available cash. No generic fees, sale proceeds for opening shorts, borrowing, variation margin, dividends, exercise, expiry processing or partial closes. The same symbol can have independent lots.
- Long settlement returns `exitPrice × quantity × contractMultiplier`. Short settlement is **signed**: `reservedNotional + (entryPrice − exitPrice) × quantity × contractMultiplier`. Opening collateral is not a loss cap. A negative settlement debits cash even if the remaining cash or equity becomes negative. New entries require sufficient cash; deposits may pay down a deficit in installments. A zero-delta settlement still records the fill and ledger event.
- Example: the option above reserves 750 and returns 900 on close, for +150. A short with the same terms returns 600 (−150); at an exit of 8 the true loss is 850, so the settlement **debits another 100** in addition to the reserved 750.
- Each position row retains `ticker` as the display symbol and includes `origin`, `instrumentType`, `direction`, `contractMultiplier`, `entryCost`, `marketValue` (signed cash value at the last recorded price) and `unrealizedPnl` (open only). Equity is available cash plus open marked values, not the sum of unsigned market exposures. Marks change only when explicitly recorded; they are not live marks. For generic longs, initial/open risk is the entry notional; for shorts `initialRiskAmount` and active `openRiskAmount` are null (**unbounded**, not zero). Summary `totalOpenRiskAmount` measures **Swing stop risk only**; `agentReservedCapital` measures collateral held for open generic lots, not their risk, and `hasUnboundedOpenRisk` flags open shorts. Generic positions have no stop (`initialStop`/`currentStop` are zero).
- `origin:"swing"` identifies old positions, which default to stock/long/1 and keep the existing monitor, stops, queued owner close and fee accounting. `origin:"agent"` positions never match the Swing watchlist or monitor, even with an identical symbol. Owner void cancels an open lot, refunds its original entry cost once and records no realized P&L; it is not an exit fill.
