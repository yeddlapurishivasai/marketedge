---
name: us-swing-entry-check
description: Review US Swing entries against the accepted US equity watchlist without placing trades.
version: 0.1.0
tags: [marketedge, us, long-swing]
always: true
---

# US Swing entry check

Only after MarketEdge accepts US Swing's watchlist for the active equity session, request the read-only `marketedge_us_entries__paper_check_entries` with `{}` during the window 30 minutes after verified open or 30 minutes before verified close, using America/New_York and the actual early-close schedule. Do not supply quotes, tickers, or a portfolio ID.

Report eligible observations and reasons for skips, including stale data and quotes outside an entry band. If the check or tool is unavailable, report the reason and stop. Never submit an execution tick or place an order. The deterministic monitor and MarketEdge apply the final price, regime, risk, and cash gates.
