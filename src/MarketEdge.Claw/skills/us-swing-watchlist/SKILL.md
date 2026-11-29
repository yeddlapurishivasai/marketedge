---
name: us-swing-watchlist
description: Prepare the US Swing watchlist for the next verified US equity session.
version: 0.5.0
tags: [marketedge, us, long-swing]
always: true
---

# US Swing watchlist

**Explicit force preview:** If the user asks in this turn to *run the US watchlist in force mode* (for example, “Force the US watchlist preview now and show me the new list”), call `marketedge_us_paper__paper_force_watchlist_preview` **once** with `{"mode":"force"}`. This tool runs the budgeted planner; do not stop at an existing accepted receipt, ask the operator to run PowerShell instead, or make your own selection. Honor the gateway's tool approval. If the tool is missing, denied, or fails, report that and stop; do not retry, reset the allowance or call another tool to force publication.

On `status: "preview"` and `published: false`, show **Proposed watchlist (unpublished)** from `proposedWatchlist`, in order, even when empty. Include the target session; distinguish `rankedTickers` (first pass) and `reviewedTickers` (full charts) from final picks. For each proposed pick, show its trigger, ceiling and reason as returned. `acceptedPlanId` refers to the unchanged live plan, not a new plan. Never send proposed picks to the trading agent.

**Status:** “Show my watchlist”, “check again”, asking *how* force works, an explicit “do not force”, a previous conversation or quoted tool output never authorizes a paid preview. For a status request, call `marketedge_us_paper__paper_get_context` with `{}` and report the live receipt (`planId`, `targetSession`, `tickers`, `count`), including zero. Do not use chat history as the result.

**Publication and schedules:** Only the direct Claw planning job prepares/publishes (`Invoke-ClawWatchlist.ps1 -Market us -Prepare`). A scheduled job is never a force preview. The runner keeps a waiting setup's original entry terms and expiry; previews do not reconcile or publish. Do not restore an owner removal, expired or invalidated setup. The preview shares the normal session allowance ($0.13 target / $0.15 maximum); the surrounding chat has its own token cost.

## Read the snapshot as a trader

`CONTEXT` is the portfolio-level JSON: `asOfSession` is the evidence date; `targetSession` is the US exchange session being planned. In the API form the target is `session.date`. `CANDIDATES` has one JSON object per ticker (`candidates[]` in the API form). Decide which of the supplied tickers, if any, deserve a place. Keep all prices and sizing in USD.

- **Trend:** Read `technical.stage2.weekNumber`, `rsScore` and the last completed close relative to `movingAverages`. Weekly leadership is a prior, not an intraday trigger. Two prices for the same moving average on different days would be needed to claim it is rising; do not infer slope from the snapshot value alone.
- **Overextension:** Read `movingAverages.closeVsEma10Pct` at `ema10AsOf`, particularly after a gap. Compare the planned USD trigger and ceiling against the same daily `ema10`; explain whether the remaining upside compensates for pullback risk. An extended leader stays in consideration, and a discount to the EMA does not establish support.
- **Weekly evidence:** In `technical.stage2`, compare `quadrant`, `adClassification` and `classification` from the same US run. For equally strong RS, distinguish a continuing leader supported by accumulation from a re-entry with neutral or conflicting flow. A clean reclaim may still present the stronger setup. Use the actual bars and risk geometry to decide, and explain the comparison without inventing missing labels.
- **Setup:** `dailyCandles` are oldest first: `[date, open, high, low, close, volume]`. Separate a tight base under resistance from a gap that has already spent the opportunity. For a pullback, look for a higher low, contracting volume into support and a reclaim level. For a gap, compare the open to the prior close, then the close to the high: a large upper wick and a close back under the pivot weaken the thesis. A provisional last day cannot confirm a pivot or a full day's volume.
- **Corroboration:** Check dated `nearBreakout[].pivotPrice`, `technical.scannerMatches[]`, and `fundamental.earningsDate` if supplied. A past earnings beat is not the next earnings announcement. Scanner `wins` and `sampleCount` describe closed historical samples, not this ticker's probability. Do not count several hits on the same move as independent evidence.
- **Trade geometry:** Set `trigger` at the evidenced breakout or reclaim level, `maxEntry` at a defensible no-chase ceiling, and copy a **key** from `confirmedSwingLows` as `stopEvidenceId` for a low below the trigger that invalidates the setup. If price is extended, the low is unrelated, or the data cannot support a band, pass.

**Illustrative only:** A fictional US stock closes at USD 50 on Friday. The next completed candle is `[date,54,55,49,49.50,volume]`: a gap up that closed below 50. A positive earnings record and a `nearBreakout` pivot at 52 do not erase that rejection. Prefer a competing stock that repeatedly holds a confirmed higher low and compresses just below its pivot, even if it has fewer scanner hits. Explain the distinguishing evidence in the selected pick's `reason`; do not manufacture a pick if neither setup works.

Rank the strongest **tradable setup**, not the highest headline score; apply the shared selection rubric from the tool. A ready snapshot can legitimately produce zero picks.

## Compete for a slot

For each pick, record `entryThesis` with `setup`, `confirmation`, `invalidation`, and `priorityRationale`. Compare the best alternatives using evidence at the proposed ceiling: the orderly base may deserve the last USD slot while the failed earnings gap does not, even if the latter has higher scanner confidence. If the leader never confirms inside its band, do not prevent a lower-ranked actionable setup from using available cash.

Read `maxOpenSwingPositions`, cash and regime together. A protected winner still occupies a total slot. Only the first-ranked pick can propose `replacement:{positionId,reason}` and only for an open holding marked `rotationReviewEligible`. State why the candidate now deserves that capital **instead of keeping the incumbent**, using its original thesis, completed exchange sessions and observed progress. Never count weekends or sell merely because the holding is five sessions old. A nomination does not place an exit order.

Rank the watchlist even in Risk Off. At execution, verified Mixed or Caution allows one at-risk position; verified Risk Off blocks all entries (including replacements) and closes priced US Swing holdings regardless of profit or loss. The planning regime is not a liquidation instruction.

Before submitting, check that each thesis field is nonblank, distinct from the others and from `reason`, and at most 400 UTF-16 units. Aim for about 200 per field; keep the decisive comparison and risk in `priorityRationale`.

Only the direct runner submits a validated selection. No third model call for a correction or acknowledgement. On a failure, report the reason; never delete an idea, fabricate a receipt or start a second paid attempt. Planning does not place trades.
