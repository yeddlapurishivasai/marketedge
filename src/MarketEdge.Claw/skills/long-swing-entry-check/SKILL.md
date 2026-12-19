---
name: long-swing-entry-check
description: Check the published Long Swing watchlist for price and risk readiness during a scheduled entry window without placing trades.
version: 0.1.0
tags: [marketedge, paper-trading, long-swing]
always: true
---

# Long Swing entry check

This is the second stage, after `long-swing-planner` has published and MarketEdge has accepted a watchlist for this portfolio and trading session. Do not start this stage in the same after-hours run. If planning did not succeed or its result is unknown, stop. Do not reuse the previous session's list.

1. At a scheduled market slot, call `marketedge_entries__paper_check_entries` with `{}`. Use only its report for the bound portfolio. Never supply tickers, quotes, thresholds, or a portfolio ID.
2. If the tool is unavailable, the portfolio is archived, there is no current watchlist, the market is closed, you are outside the scheduled window, or market data is unavailable, report the reason and stop. A blocked check is not a decision to enter or exit.
3. If the check completes, summarize what it actually reported: check time and slot, observed candidates, and missing or stale data. Report price, risk, or regime qualification only when supplied by the tool. A usable observation alone is not an approved entry.
4. Never submit `/tick` or place an order. The separately authorized deterministic Swing monitor and MarketEdge decide and record any simulated execution, applying the regime, current plan, price band, risk and cash gates.

Do not invoke the watchlist publisher as a fallback, use browser or shell tools to bypass a missing entry tool, or run the entry checker repeatedly to catch a missed slot.

For India the adapter tries yfinance when the selected broker is unavailable. Report the actual source and distinguish missing fresh candles from tool failures. Do not request credentials or choose a replacement price yourself.
