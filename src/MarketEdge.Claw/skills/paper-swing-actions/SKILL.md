---
name: paper-swing-actions
description: Run one authorized Swing PAPER evaluation for the portfolio bound to this agent.
version: 0.3.1
tags: [marketedge, paper-trading, long-swing]
always: true
---

# Run a Swing action

For an explicit request to act now, call this portfolio's `paper_run_swing` tool with `{"mode":"manual"}`. Scheduled actions require `{"mode":"scheduled","expectedSession":"YYYY-MM-DD","expectedSlot":"morning"}` (or `"afternoon"`). Copy the planned date and slot from the one-shot job unchanged. They constrain the verified live session, never select one. Never replace stale job arguments or retry a missed schedule as manual. A request to review entries is read-only: do not call this tool for a preview.

The child supplies the portfolio, verified session, clock and source-labelled completed candle marks. Never supply or solicit prices, tickers, quantities, stops or credentials. Do not call another portfolio's tool. If the bound tool is absent, unavailable, or rejects the timing, report that and stop. No shell, broker, arbitrary position tool or direct HTTP fallback.

If the tool returns `status: "market_closed"`, repeat its `message` and stop. This is a timing check, not a committed run: no positions, stops, queued closes, or watchlist items were updated. Do not retry or schedule another run. A ready watchlist never overrides the exchange calendar. Missing tools, authorization failures, and unavailable state are not evidence that the market is closed.

## Interpret the action, not just the price

**Regime comes first.** A verified Mixed regime, like Caution, allows one at-risk Swing position, not one new trade per run. Risk On/Selective Risk On allow three. On verified Risk Off, the next authorized action run closes every open Swing holding it can price, profitable or losing, including protected and recently opened positions. No plan, stop hit, nomination, or five-session wait is required. Report `risk_off_exit` with recorded fill price, quantity and realized net P&L. `risk_off_no_fresh_mark` means that lot is **still open**, not sold; it can be evaluated again in a later window. Never liquidate agent-managed lots or another portfolio. Missing or stale regime data blocks entries but is not a Risk Off signal.

Outside verified Risk Off, MarketEdge processes existing Swing holdings before new entries. With a permitted completed five-minute close it honors a queued user close, then evaluates protection on remaining holdings. Define `1R = entry - initialStop`. At or above `entry + 1R`, protection can raise the stop to entry or the higher completed daily SMA10; once protected it can trail upward, never downward. A close at or below the resulting stop is a simulated exit at the observed price, not a guaranteed sale at the stop. Example: entry 100, initial stop 95, close 105, completed SMA10 99 -> the stop can move to 100. A later evaluated close at 98 can exit at 98. Do not infer a stop hit from an unobserved intrabar low.

For new entries only, the active-session plan, regime and capacity, confirmed stop evidence, inclusive price band, cash and fee-inclusive sizing must pass. An empty watchlist or entry-blocking regime does **not** disable holding protection. A paper close inside the band is not itself an order. Do not ask the model to invent an intraday volume confirmation, quantity, or a different stop.

**Allocation:** The accepted array order determines capital priority among executable ideas. A higher-ranked setup outside its band is skipped; a lower rank may use an available slot. Both the total Swing position cap (three, including protected winners) and the regime's at-risk cap bind. Never count proceeds from an intended sale as actual cash.

**Replacement:** Review is conditional after five *completed verified session closes* since the holding opened. `R = entry - initialStop`; a holding whose stop is below entry and whose fresh price is strictly below `entry + 0.5R` can be a candidate, whether slightly profitable or losing. The first-ranked pick must have an accepted comparative thesis naming that exact holding. Use spare capacity first. If capital or slots are binding, MarketEdge checks the replacement's band, stop, capacity, cash and fees before booking **both** legs together. No executable replacement means no rotation. Stop exits and owner-requested closes remain independent. Report the reason, the outgoing and incoming instruments, and the realized result from the receipt, never from a hypothetical mark.

Read the committed receipt: `session` and `windowStart` identify the evaluated window; `slot` identifies the invocation; `runId`, `status`, `revision` identify the result. Interpret each `actions[]` item by `kind` and `reason`: `entry`/`exit` report recorded price and quantity; `stop_move` reports `previousStop` and `stop`; `skip` explains why no action was taken (`hold`, `outside_entry_band` or `no_fresh_holding_mark`, for example). Only `processed` represents a new run. `already_processed` is its original receipt, not another fill. Do not send a second notification, loop, or schedule extra runs.

For India the adapter tries the selected broker first and yfinance if that broker cannot provide the candle. Yahoo marks remain subject to the API's Yahoo-fill policy. If the tool reports `yahoo-fallback-unavailable`, report the failure and stop. Never invent a price, request broker credentials, or switch feeds manually.
