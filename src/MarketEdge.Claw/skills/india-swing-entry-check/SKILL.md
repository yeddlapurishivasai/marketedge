---
name: india-swing-entry-check
description: Review India Swing entries against the accepted NSE watchlist without placing trades.
version: 0.1.0
tags: [marketedge, india, long-swing]
always: true
---

# India Swing entry check

Only after MarketEdge accepts India Swing's watchlist for the active NSE session, request the read-only `marketedge_india_entries__paper_check_entries` with `{}` during the five-minute window 30 minutes after verified open or 30 minutes before verified close (normally 09:45 and 15:00 Asia/Kolkata). Do not supply quotes, tickers, or a portfolio ID.

Report eligible observations and reasons for skips, including stale data and quotes outside an entry band. If the check or tool is unavailable, report the reason and stop. Never submit an execution tick or place an order. The deterministic monitor and MarketEdge apply the final price, regime, risk, and cash gates.

The adapter tries Zerodha first, then yfinance for an unavailable Kite candle or login. Identify Yahoo observations as Yahoo, not Kite. If neither source has the completed candle, report the missing mark; if the tool reports `yahoo-fallback-unavailable`, report the failed check. Do not request credentials, supply prices, or call another feed yourself.
