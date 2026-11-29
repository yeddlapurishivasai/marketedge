---
name: paper-position-fills
description: Use one portfolio-bound paper_position tool to list, enter, mark, or close simulated long or short stocks, options, or futures.
version: 0.2.0
tags: [marketedge, paper-trading, execution]
---

# Manage the bound PAPER portfolio

Use the **same portfolio agent** and its `paper_position` tool (example: `marketedge_paper__paper_position`). Its schema lists the actions enabled for this portfolio. A missing action means stop—not another agent, tool, HTTP client, or broker. Watchlist publication alone is not an instruction to trade.

| Intent | Call |
|---|---|
| Inspect | `{"action":"list"}`. This does not mark or settle anything. |
| Enter | `action:"entry"` plus `requestId`, the full `symbol`, `instrumentType` (`stock`, `option`, `future`), `direction` (`long`, `short`), `quantity`, `contractMultiplier`, `price`, `observedAt`, `source`. Confirm contract multiplier; stock requires 1. |
| Mark | `action:"update"` plus `positionId`, `requestId`, `price`, `observedAt`, `source`. Only the mark changes. Report the `updated` receipt, not a fill. |
| Exit | `action:"close"` plus the same fields as a mark. This settles the entire agent-origin position by UUID, not by symbol. |

Use the original timestamp with explicit UTC offset and source `"simulated"`. Never invent a price, use today's time for an older mark, or pass portfolio, market, URL or revision. Use a strictly positive entry price; zero may mark or close a worthless option. The API checks the instrument by position ID. Entry collateral is not a stop or a maximum loss: report signed cash and P&L without flooring losses.

Record a new non-nil request UUID and the complete payload **before** each intended write. After an uncertain response, reconcile where allowed or replay exactly that ID and payload. The API returns the original receipt on replay. A stale mark, conflict or denied action is not permission to change the timestamp, invent a new ID, or switch credentials.
