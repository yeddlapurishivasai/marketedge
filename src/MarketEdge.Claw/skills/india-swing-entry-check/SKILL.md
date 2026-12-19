---
name: india-swing-entry-check
description: Review India Swing entries against the accepted NSE watchlist without placing trades.
version: 0.2.0
tags: [marketedge, india, long-swing]
always: true
---

# India Swing entry check

Only after MarketEdge accepts India Swing's watchlist for the active NSE session, request the read-only `marketedge_india_entries__paper_check_entries` with `{}` during the five-minute window 30 minutes after verified open or 30 minutes before verified close (normally 09:45 and 15:00 Asia/Kolkata). Do not supply quotes, tickers, or a portfolio ID.

## Interpret the entry report

Read the report header first: `portfolioId`, `market`, `session`, `slot`, `scheduledAt`, `checkedAt`, `regime`, `regimeCurrentForSession`, `reason`. This is a preview: `dryRun: true`, `tradingWrites: 0`, `riskEvaluated: false`, `executionAuthorized: false`. A skipped window or blocked regime is not a rejected ticker or a sell signal.

For each `candidates[]` row, `band.trigger` and `band.maxEntry` are the accepted plan in INR. `observation` is either absent or `{ticker, price, observedAt, source}` for a completed five-minute close. `observedAt` is the bar end, not the download time. `priceBandResult` compares the close to the inclusive band: `below_trigger` means wait; `in_band` means the **price condition only** is met; `above_max_entry` means do not chase. Read the row `reason` and `missingOrStale` before interpreting a missing comparison. No OHLC path, intraday volume, order-book data or evidence of a retest is returned.

**Illustrative only:** For band `[100, 101]`, closes at 99.90, 100.40 and 101.20 would be below, in, and above respectively. A high of 102 followed by a close at 99.90 is **not** a confirmed entry. Report ticker, observed price/time/source, band and reason; never report “bought” from this check. MarketEdge separately validates stop evidence, capacity, cash and sizing before a simulated fill.

If the check or tool is unavailable, report the reason and stop. Never submit an execution tick or place an order.

Verified Mixed/Caution allow one at-risk position, not one new fill per check. Verified Risk Off blocks buying; only an authorized action run can close the portfolio's Swing holdings. This preview cannot confirm liquidation. A stale regime is not a sell signal.

The adapter tries the owner's selected Zerodha or Sahi account first, then yfinance for an unavailable broker candle or login. Identify Yahoo observations as Yahoo, not a broker. If neither source has the completed candle, report the missing mark; if the tool reports `yahoo-fallback-unavailable`, report the failed check. Do not request credentials, supply prices, or call another feed yourself.
