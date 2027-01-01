# Telegram for paper portfolios

Open **Telegram** from either market. A single bot serves the configured tenant.
Any signed-in user in that tenant can replace its write-only token or manage
shared destinations. Add the bot to a private forum supergroup with permission
to post. Enter a destination label and paste a non-General topic link, for example
`https://t.me/c/1234567890/42`. Send the test and confirm it in the intended
topic before saving. Names alone cannot address private groups. Repeat for
additional topics. Replacing the bot requires re-verifying topics.

**Telegram** and **Portfolio Settings** look up the saved bot's display name,
@username and ID, and the actual Telegram group title alongside each saved
destination label and topic number. These read-only lookups (`getMe` and
`getChat`) never post messages or reveal the token. Use **Refresh** on the
Telegram page to pick up a rename. If a lookup fails, saved destinations and
their IDs remain available; the lookup does not change where messages go.

In each **Paper Portfolio → Settings**, select any number of verified topics
or none. Everyone able to read those topics can see the portfolio messages.
Shared destination edits apply to future messages for **all** subscribers.
Messages already queued are never redirected to changed destinations.

The portfolio worker sends notifications directly to Telegram. It does not
accept incoming commands. Each destination gets the same formatted watchlist summary,
trade and stop changes, and a digest when the closing candle has no action.
Quiet intraday candles send nothing. Delivery is tracked separately per topic
and part. An unconfirmed send is not automatically repeated; do not rerun a
review or trade to recover it. A failure does not undo recorded activity.

**Looked at** counts candidate summaries supplied to the first model pass.
**Shortlisted** counts AI finalists; the budgeted chart review may cover fewer.
**Selected** counts new picks, not retained setups or filled trades.

**Intraday Options Scalping** sends paper entries, exits, critical alerts and
the session summary to its current verified topics. Review vetoes stay in
the workbench. A portfolio may start with no topics and subscribe later.
Failed model requests get a **REVIEW FAILED** message with safe diagnostics,
not a rejection or a trade call. The summary separates approvals, rejections,
failures, expirations and budget/context blocks. **FEED RESTORED** means
fresh quotes have resumed, not that a gap during an open position was safe.
Check that interval; the worker keeps new entries locked for the day and
flags the gap in the summary.

NIFTY paper entries highlight **BUY** with the actual strike, CE (CALL) or PE (PUT), expiry,
quantity and broker symbol. **SELL** repeats that entry contract even when
the nearest strike has changed. Both messages show the NIFTY entry, SL and
target with index points above or below entry, separate from option
premiums and INR P&L. A points-only trade has no option order; an
unpriced exit shows the original contract and pending reconciliation, not a
made-up fill. QQQ reports points only.

New NIFTY and QQQ entries show one pullback level (EMA9 or EMA21) or a
separate **Session average bounce** / **Session average rejection**. A reclaim
or failed reclaim is identified in parentheses. The average is unweighted.
Older recordings can still show combined EMA and VWAP labels.

**Stop session** sends the usual paper exit when a position closes, followed
by the session summary. An owner-initiated exit says **Stopped by owner**.
A protective exit that happens first keeps its actual reason. Stopping while
flat produces only the summary, not a sell message.

Simulation defaults to preview only on every run. **Send simulation messages
to daily topics** really sends to the displayed daily topics, with a
**SIMULATION - NOT A LIVE CALL** heading, date and run ID. No new topic is
selected automatically. Changed bindings are never redirected. Sending follows
real time, so delivery can still be pending after accelerated processing ends.
History playback does not resend. Check **Delivery by topic** for the result.
