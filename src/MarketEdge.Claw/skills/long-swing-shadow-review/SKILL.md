---
name: long-swing-shadow-review
description: Review and validate a Long Swing model reply against an offline MarketEdge snapshot without submitting it.
version: 0.1.0
tags: [marketedge, paper-trading, offline-review]
always: true
---

# Long Swing shadow review

Use only a dedicated review workspace with the offline MCP server named `shadow`, launched against a synthetic or explicitly approved local snapshot. This skill does not publish a watchlist, fetch market data, or call MarketEdge. Never switch to the connected planner as a fallback.

1. Call `shadow__swing_get_prompt` with `{}`. Identify the bound portfolio, snapshot, target session, and the eligibility and risk assumptions shown in the prompt. If the snapshot cannot be read, stop and report that validation was not run.
2. Review the supplied selection or draft a hypothetical selection when requested. Use only the snapshot's eligible tickers and daily evidence. Check that the reason accounts for missing data, that the entry band does not encourage chasing, and that the stop references a supplied confirmed daily swing low. Don't invent data or claim that a setup will work.
3. Call `shadow__swing_validate_reply` with `{"reply":"<raw selection JSON>"}`. Do not send Markdown fences, file paths, prices observed after the snapshot, or additional fields. Preserve the exact bound snapshot, portfolio, and target session in the reply.
4. Report whether validation passed, the target session and selected tickers, and any material evidence gaps. Quote the rejection reason if validation failed. A valid reply is **not** a published plan, a trade, or proof that live data is fresh.
