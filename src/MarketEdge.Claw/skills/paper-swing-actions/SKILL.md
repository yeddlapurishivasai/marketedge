---
name: paper-swing-actions
description: Run one authorized Swing PAPER evaluation for the portfolio bound to this agent.
version: 0.1.0
tags: [marketedge, paper-trading, long-swing]
always: true
---

# Run a Swing action

For an explicit request to act now, call this portfolio's `paper_run_swing` tool with `{"mode":"manual"}`. Scheduled actions require `{"mode":"scheduled","expectedSession":"YYYY-MM-DD","expectedSlot":"morning"}` (or `"afternoon"`). Copy the planned date and slot from the one-shot job unchanged. They constrain the verified live session, never select one. Never replace stale job arguments or retry a missed schedule as manual. A request to review entries is read-only: do not call this tool for a preview.

The child supplies the portfolio, verified session, clock and source-labelled completed candle marks. Never supply or solicit prices, tickers, quantities, stops or credentials. Do not call another portfolio's tool. If the bound tool is absent, unavailable, or rejects the timing, report that and stop. No shell, broker, arbitrary position tool or direct HTTP fallback.

An empty watchlist or entry-blocking regime does **not** disable protection or pending user closes. Let the deterministic engine evaluate them. Summarize the receipt's `actions` and `runId`; do not infer trades from a quote or promise an exit when a mark is missing. `already_processed` is the original run, not new activity. Do not send a second notification. Do not loop or schedule extra runs.

For India the adapter tries Zerodha first and yfinance if Kite cannot provide the candle. Yahoo marks remain subject to the API's Yahoo-fill policy. If the tool reports `yahoo-fallback-unavailable`, report the failure and stop. Never invent a price, request broker credentials, or switch feeds manually.
