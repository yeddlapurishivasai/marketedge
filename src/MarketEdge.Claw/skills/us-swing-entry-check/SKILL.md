---
name: us-swing-entry-check
description: Review US Swing entries against the accepted US equity watchlist without placing trades.
version: 0.2.0
tags: [marketedge, us, long-swing]
always: true
---

# US Swing entry check

Only after MarketEdge accepts US Swing's watchlist for the active equity session, request the read-only `marketedge_us_entries__paper_check_entries` with `{}` during the window 30 minutes after verified open or 30 minutes before verified close, using America/New_York and the actual early-close schedule. Do not supply quotes, tickers, or a portfolio ID.

## Interpret the entry report

Read the report header first: `portfolioId`, `market`, `session`, `slot`, `scheduledAt`, `checkedAt`, `regime`, `regimeCurrentForSession`, `reason`. This is a preview: `dryRun: true`, `tradingWrites: 0`, `riskEvaluated: false`, `executionAuthorized: false`. On a shortened session trust the supplied times. A closed market or unavailable regime is not an instruction to exit.

Each `candidates[]` row compares `observation.price` (completed five-minute close, USD) with the accepted `band.trigger` and `band.maxEntry`. `observation.observedAt` is the candle end; `source` labels the provider. `priceBandResult` is `below_trigger` (wait), `in_band` (inclusive; price condition only), or `above_max_entry` (do not chase). A missing or stale quote is not a zero price. Inspect `reason` and `missingOrStale`; `yahoo_observation_only` does not establish that Yahoo fills are permitted. No intraday volume, candle sequence or retest confirmation is supplied.

**Illustrative only:** For a USD 52-53 plan, a gap to 56 and a sampled close at 55.50 is `above_max_entry`. Do not revise the ceiling to fit it. A later checked close of 52.75 is `in_band`, not “bought”; only a committed action receipt can establish a fill. Report ticker, time/source, observed close, band and reason.

If the check or tool is unavailable, report the reason and stop. Never submit an execution tick or place an order.

Verified Mixed/Caution allow one at-risk position, not one new fill per check. Verified Risk Off blocks buying; only an authorized action run can close the portfolio's Swing holdings. This preview cannot confirm liquidation. A stale regime is not a sell signal.
