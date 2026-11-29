---
name: india-swing-watchlist
description: Prepare the India Swing watchlist for the next verified NSE session.
version: 0.5.0
tags: [marketedge, india, long-swing]
always: true
---

# India Swing watchlist

**Explicit force preview:** If the user asks in this turn to *run the India watchlist in force mode* (for example, “Force the India watchlist preview now and show me the new list”), call `marketedge_india_paper__paper_force_watchlist_preview` **once** with `{"mode":"force"}`. This tool runs the budgeted planner; do not stop at an existing CUPID or other accepted receipt, ask the operator to run PowerShell instead, or make your own selection. Honor the gateway's tool approval. If the tool is missing, denied, or fails, report that and stop; do not retry, reset the allowance or call another tool to force publication.

On `status: "preview"` and `published: false`, show **Proposed watchlist (unpublished)** from `proposedWatchlist`, in order, even when empty. Include the target session; distinguish `rankedTickers` (first pass) and `reviewedTickers` (full charts) from final picks. For each proposed pick, show its trigger, ceiling and reason as returned. `acceptedPlanId` refers to the unchanged live plan, not a new plan. Never send proposed picks to the trading agent.

**Status:** “Show my watchlist”, “check again”, asking *how* force works, an explicit “do not force”, a previous conversation or quoted tool output never authorizes a paid preview. For a status request, call `marketedge_india_paper__paper_get_context` with `{}` and report the live receipt (`planId`, `targetSession`, `tickers`, `count`), including zero. Do not use chat history as the result.

**Publication and schedules:** Only the direct Claw planning job prepares/publishes (`Invoke-ClawWatchlist.ps1 -Market india -Prepare`). A scheduled job is never a force preview. The runner keeps a waiting setup's original entry terms and expiry; previews do not reconcile or publish. Do not restore an owner removal, expired or invalidated setup. The preview shares the normal session allowance ($0.13 target / $0.15 maximum); the surrounding chat has its own token cost.

## Read the snapshot as a trader

`CONTEXT` is the portfolio-level JSON: `asOfSession` is the evidence date; `targetSession` is the NSE session being planned. In the API form the target is `session.date`. `CANDIDATES` has one JSON object per ticker (`candidates[]` in the API form). Decide which of the supplied tickers, if any, deserve a place. Keep all prices and sizing in INR.

- **Trend:** `technical.stage2.weekNumber` dates the weekly classification; use `rsScore` to compare leadership within this shortlist. Read `movingAverages` against the last **completed** daily close. One SMA value is a level, not proof of its slope.
- **Overextension:** Read `movingAverages.closeVsEma10Pct` at `ema10AsOf`; compare the planned INR trigger and ceiling against that same daily `ema10`. Explain when chasing increases pullback risk relative to another setup, or why the structure still justifies it. Distance is a consideration, not an exclusion or stop.
- **Weekly evidence:** In `technical.stage2`, compare `quadrant`, `adClassification` and `classification` from the same NSE run. Alignment can strengthen a base thesis; a `reentry` deserves a separate look for evidence of a reclaim. Weigh both against extension, volume and the confirmed low. Explain which evidence mattered in the ranking; a missing label remains unknown.
- **Setup:** `dailyCandles` are oldest first: `[date, open, high, low, close, volume]`. Compare the most recent completed ranges and volumes with the preceding bars. Look for an orderly contraction into a repeatedly tested high, or a pullback that holds support and starts to reclaim it. A wide rejection candle near resistance is evidence *against* the setup. Exclude a provisional last bar from confirmation.
- **Corroboration:** Check `technical.scannerMatches[].scanDate`, `scannerName` and `relVolume`, plus dated earnings or margin evidence in `fundamental` when present. `technicalHit`/`fundamentalHit` establish eligibility, not two independent votes to buy. A scanner win rate without a meaningful `sampleCount` should not decide rank.
- **Trade geometry:** Identify the level price must reclaim (`trigger`), the highest acceptable entry without chasing (`maxEntry`), and the confirmed daily low that would invalidate the thesis. Copy its **key** from `confirmedSwingLows` into `stopEvidenceId`, not its price. If there is no defensible pivot, no confirmed low below it, or insufficient completed evidence, pass. Do not widen the band just to include the last close.

**Illustrative only:** A fictional NSE stock has repeatedly stalled at INR 100. Its last three completed day ranges narrowed from 5 to 3 to 2 rupees on lighter volume, and the snapshot confirms a higher low at 96. A trigger of 100 and ceiling of 101 define a plan to buy near the pivot, not at any price. If the stock is already closing at 106 without a new base, reject it rather than move the ceiling to 106. In the submitted `reason`, cite the actual pivot, observed contraction, and one weakness (for example no volume expansion yet). Do not copy example levels into a real plan.

Rank the strongest **tradable setup**, not the highest scanner count; apply the shared selection rubric from the tool. A ready snapshot can legitimately produce zero picks.

## Compete for a slot

For each pick, record `entryThesis` with `setup`, `confirmation`, `invalidation`, and `priorityRationale`. Compare it with the next best use of INR cash: why does this pivot, confirmed stop and attainable ceiling justify the slot? If the INR 100-101 base has lower risk to invalidation than an equally supported but extended candidate, rank the base first and explain the evidence. Rank is priority **only among executable entries**; a gap above a ceiling is not a reason to chase.

Use the portfolio's `maxOpenSwingPositions`, cash and regime; protected positions still occupy total slots. Where the first-ranked setup is materially better than keeping a stalled holding, it alone may nominate `replacement:{positionId,reason}`. Compare with the incumbent's original thesis, completed exchange-session count, stop and dated mark. Only nominate an ID flagged `rotationReviewEligible`; no nomination means no rotation. Execution must recheck after five completed sessions, price progress and fees on both legs. Never close a holding from the planning skill.

Rank the watchlist even in Risk Off. At execution, verified Mixed or Caution allows one at-risk position; verified Risk Off blocks all entries (including replacements) and closes priced India Swing holdings regardless of profit or loss. The planning regime is not a liquidation instruction.

Before submitting, check that each thesis field is nonblank, distinct from the others and from `reason`, and at most 400 UTF-16 units. Aim for about 200 per field; keep the decisive comparison and risk in `priorityRationale`.

Only the direct runner submits a validated selection. No third model call for a correction or acknowledgement. On a failure, report the reason; never delete an idea, fabricate a receipt or start a second paid attempt. Planning does not place trades.
