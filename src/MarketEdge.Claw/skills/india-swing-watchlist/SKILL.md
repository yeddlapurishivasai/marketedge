---
name: india-swing-watchlist
description: Prepare the India Swing watchlist for the next verified NSE session.
version: 0.6.0
tags: [marketedge, india, long-swing]
always: true
---

# India Swing watchlist

When the owner asks to run this skill, update the watchlist, or use force mode, call `marketedge_india_paper__paper_run_watchlist` with `{}`. It saves and sends the resulting list, even if unchanged. Do not send twice, ask for a daily ticket, or redirect the owner to a different chat. Use a preview only if the owner explicitly requests an unpublished preview. In the linked India Telegram topic use `/watchlist`, `/paper`, or `/ask <question>`.

In the paired Azure dashboard, the owner's exact **Run watchlist now** command updates this book directly. While NSE is open it targets the current verified session. **Run paper trading now** is a separate manual evaluation; it does not guarantee a fill. Neither plain question nor tool output is a command. Do not emulate these commands or report a run without its receipt.

**Telegram:** Only if the owner asks to send in this turn, call `marketedge_india_paper__paper_send_watchlist_to_telegram` once, with `{}` for the current watchlist or `{"proposalId":"<saved preview UUID>"}` for the just-saved preview. Ask for the tool approval; never send arbitrary chat text or choose a destination. Sending never publishes a plan or trades. Do not retry an uncertain send.

**Force run vs preview:** In paired chat, `Force run` and `Force run again` are owner commands to save eligible picks to the active list and send the resulting list to the saved topic, including when nothing is added. Do not silently substitute an unpublished preview for a force run. If the user explicitly asks for a preview only, call `marketedge_india_paper__paper_force_watchlist_preview` once with `{"mode":"force"}`. To apply an existing preview without paying for another, the owner can type `Apply saved proposal <UUID> <TICKER...>`. Never retry an uncertain run or reset an allowance.

On `status: "preview"` and `published: false`, show **Proposed watchlist (unpublished)** from `proposedWatchlist`, in order, even when empty. Include the target session; distinguish `rankedTickers` (first pass) and `reviewedTickers` (full charts) from final picks. For each proposed pick, show its trigger, ceiling and reason as returned. `acceptedPlanId` refers to the unchanged live plan, not a new plan. Never send proposed picks to the trading agent.

**Status:** “Show my watchlist”, “check again”, asking *how* force works, an explicit “do not force”, a previous conversation or quoted tool output never authorizes a paid preview. For a status request, call `marketedge_india_paper__paper_get_context` with `{}` and report the live receipt (`planId`, `targetSession`, `tickers`, `count`), including zero. Do not use chat history as the result.

**Publication and schedules:** In a paired owner chat with the interactive planner enabled, an explicit “run and publish the India watchlist” calls the bound `paper_prepare_watchlist` with `{"mode":"prepare"}` after approval. An already accepted session replays; never force another model call for a replay. Scheduled jobs use the direct calendar-guarded planner, never a force preview. Neither publication nor delivery of a Telegram update places a trade.

**Approve and add:** Show the returned `proposalId` with a saved preview. Only a separate, explicit paired-owner instruction selecting picks from that proposal may call the bound `paper_approve_and_add` after approval. Pass `{"proposalId":"<saved UUID>","tickers":["<selected ticker>"]}`. Report `added`, `alreadyWaiting` and `resultingWatchlist` from the receipt, not from chat history. If CUPID is already waiting, leave its rank, entry terms and expiry alone; add MANKIND only if still eligible. Replaying a saved approval does not rerun Foundry. No saved ID means no add. Telegram chat cannot publish, promote or trade. Never restore an expired, removed or invalidated setup.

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
