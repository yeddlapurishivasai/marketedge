---
name: us-swing-watchlist
description: Prepare the US Swing watchlist for the next verified US equity session.
version: 0.1.0
tags: [marketedge, us, long-swing]
always: true
---

# US Swing watchlist

For a scheduled job, call `marketedge_us_paper__paper_get_context` with `{"mode":"scheduled","expectedSession":"YYYY-MM-DD"}`, copying the intended completed US equity session from the job (including verified early closes). Stop if the date is missing or rejected; never retry a schedule in manual mode or substitute today's date. For an explicit manual run use `{}`. In a server-side run, MarketEdge supplies the snapshot directly. A manual run during market hours can use provisional candles. Use only the bound US Swing portfolio and USD snapshot. If the context is unavailable or for another market, report the reason and stop without submitting.

If the fresh context contains `acceptedPlan`, stop. Report “already prepared” with its `planId`, `targetSession`, `tickers` and `count`, including zero. Do not select again or call `paper_submit_plan`. The receipt describes the original selection, not the current active items; never restore an owner removal.

Otherwise use the selection contract, evidence, and risk rules from the returned planning prompt. Select only qualified setups, rank them with supporting evidence, and include a valid entry band and supplied swing-low stop. An empty watchlist means a ready snapshot was reviewed and no setup qualified; it must not mask a failed context read.

In Claw, submit the selection once with `marketedge_us_paper__paper_submit_plan` as `{"reply":"<raw selection JSON>"}`. Report acceptance only after the tool confirms it. On the server, return just the raw selection JSON; MarketEdge validates and publishes it. Never place trades or invoke the entry check here.
