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

The portfolio worker posts directly to Telegram, without Claw, inbound commands
or a listener. Each destination gets the same formatted watchlist summary,
trade and stop changes, and a digest when the closing candle has no action.
Quiet intraday candles send nothing. Delivery is tracked separately per topic
and part. An unconfirmed send is not automatically repeated; do not rerun a
review or trade to recover it. A failure does not undo recorded activity.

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

## Historical Claw integration (retired)

The examples below document the original message format and the old integration.
The linking, listener, skill and gateway setup instructions no longer apply.

Use one bot in a private, **forum-enabled supergroup**, with separate topics such as *India Swing* and *US Swing*. A topic selects a portfolio; it is **not** an access boundary for group members who can read posts. Only the linked owner's numeric Telegram user ID may initiate a conversation or confirm a paid preview.

On the Azure gateway, use **Settings → Run Claw skills from Telegram → Link my Telegram account** once. Send the displayed `/link` command privately to the bot. This keeps both previously verified topics in the same group. Only the linked sender in an enabled, saved topic may use `/ask <question>`, `/watchlist`, `/paper`, or `/schedule`; a plain-text message in that topic is treated as `/ask` for the topic's portfolio. The linked sender can also message the bot directly: plain text or `/ask <question>` in the private chat is answered there from both the India and US watchlist status (runs still require a topic). Append `@YourBotName` in groups if needed. With group privacy mode on, Telegram only delivers commands and replies to the bot's messages; to ask in plain text inside a topic, disable privacy mode in BotFather (`/setprivacy` → Disable, then remove and re-add the bot) or make the bot a group admin. `/ask` and `/schedule` cannot write. `/paper` evaluates paper trades only; `/watchlist` runs the skill and sends the resulting SQL list, even when unchanged. No extra Azure worker, webhook, token copy or browser pairing for Telegram is needed. The API reads Telegram with the existing encrypted credential and advances the update offset **before** dispatch; a missed reply never replays a trade. A plain **Send test message** only tests outbound delivery.

## What goes where (including the optional inbound deployment)

| Action | Paired Claw chat | Telegram topic | Unattended schedule |
|---|---|---|---|
| Current watchlist and portfolio questions | Yes | Yes, for the linked owner | No |
| Force preview | Explicit, confirmed; unpublished | Explicit, confirmed; unpublished | Never |
| Prepare a watchlist or replay the accepted result | Explicit, confirmed on an enabled binding | No | Nightly, after verified close |
| Approve and add saved preview picks | Explicit, confirmed on an enabled binding | No | Never |
| Evaluate paper Swing entries/exits | Explicit, with a bound executor | No | Only in the verified morning/afternoon windows |

**Example:** if CUPID is already waiting, approving an eligible MANKIND pick adds MANKIND without changing CUPID's trigger, expiry or thesis. Replaying the same add does not add another row, buy anything, send a second notification, or call Foundry. A stale proposal or an owner removal is not overridden. Use a saved proposal identifier, not text copied from an older chat. A normal request to prepare a plan for a session that already has an accepted plan is a replay, not an instruction to re-screen.

## Set up an outbound topic from Settings (no listener)

In the portfolio's **Settings → Telegram settings → Send from Claw to a Telegram topic**, use the saved bot. Add it to your private forum supergroup with permission to post. Copy the intended **topic link** (for example `https://t.me/c/1234567890/42`), or a message link containing an explicit topic ID, into the appropriate market's field. Do not copy a generic group invite or a non-topic message link. Click **Send test message**, look in that exact topic for the plain MarketEdge test, then **I saw the test — save topic**. Confirmation expires after ten minutes. Do this separately for India and US; each needs its own non-General topic. Refresh to check the saved destination. **Remove destination** disconnects an outbound-only mapping.

The API tests the numeric destination with the existing encrypted bot credential. It sends fixed text, not portfolio data, and checks Telegram's returned chat and thread before allowing save. No bot token goes to Claw or the browser on read. Testing, saving or clearing does not start a skill, poll for incoming messages, enable notifications, or forward browser replies. If the owner already uses a linked inbound bot, preserve its routing and use the optional inbound settings instead. Linking/relinking or rotating the shared bot invalidates existing bindings.

After saving, ask `india_swing` or `us_swing` to **send my current watchlist to my Telegram topic** and approve the tool once. A later explicit request is a new send. To share a saved, still-valid force preview, request the preview first, then ask to send that proposal; the send is separately approved and labelled unpublished. The server selects the destination and builds the message from SQL tickers and the session, not model prose, prices, or credentials. An ambiguous send is not retried. No native Telegram receiver, listener heartbeat, or portfolio schedule is needed.

## Watchlist automation completion messages

Native scheduled watchlist jobs (including **Run** on the native automation) perform a complete pending-setup review and new selection. Their completion message reports reviewed, retained, waiting-for-retest, suspended, retired, unavailable and newly added counts, along with the globally ranked priority queue. Suspended and review-unavailable setups are explicitly entry-blocked. Review terms and expiry are not silently moved to chase the market. The summary is read from the committed SQL review receipt, not accepted as model-written notification text. If notification is unconfirmed, the committed review remains authoritative; do not rerun inference merely to resend it.

The nightly receipt also preserves the full ordered AI shortlist, the complete screened count, the budget-limited chart-reviewed prefix, and the actual new selections separately. For example, ten shortlisted, one chart-reviewed and zero selected is valid; it must not become "shortlist unavailable" or be replaced with retained watchlist tickers. The API validates shortlist membership and prefix order, computes counts from its snapshot, and formats the notification from the stored receipt. Older receipts that genuinely lack metadata remain explicitly unavailable; do not rerun a paid model or invent historical symbols to fill them.

Explicit owner gateway/Telegram watchlist additions keep their existing per-run counts and ranked shortlist alongside the current SQL watchlist:

```text
[India Swing] Current watchlist
Session: 2026-12-01

Stocks (2)
1. TCS
2. INFY

Run summary
Looked at: 237
Shortlisted: 3
Selected: 1

AI-shortlisted finalists
1. TCS
2. RELIANCE
3. INFY

Selected for watchlist this run
1. INFY

Saved stock plans (2)
Prices in INR; not orders.

INFY
Entry band: 100.00 - 102.00
Initial SL: 95.00
Quantity cap: 10
Risk at cap: INR 71.97
Valid: 2026-12-01 to 2026-12-14
Status: active

Watchlist run complete
New picks added.
```

The example is illustrative and abbreviates the saved stock plans. Telegram renders the title, section headings and stock-plan tickers in **bold**, with blank lines between sections and each stock's details on separate lines. Formatting uses Telegram text entities, not Markdown/HTML parsing, so ticker punctuation, `&`, `<` and `>` remain literal. Multipart messages repeat a market/session header; splitting preserves bold ranges, Unicode characters and every detail. Current-list and unpublished-preview sends use the same readable title and numbered stock list.

**Looked at** counts candidate summaries supplied to the first model pass, not all exchange-listed stocks. **Shortlisted** is the full ranked AI finalist list; a budgeted deep review may examine fewer of those finalists. **Selected** counts final picks from this run, not retained waiting setups and not filled paper trades. Empty lists say `None.`. A known no-screen replay reports zero looked at/shortlisted/selected while retaining the current watchlist above. Older senders without run metadata are labelled `Counts unavailable`, never assigned invented zeros.

The API accepts these informational counts/ticker lists only from the bound planner, validates the count relationships and shortlist membership, and checks selected tickers against that portfolio's accepted SQL plan. Metadata cannot add a ticker or authorize a trade. Completion messages also show saved stock plans: entry trigger/ceiling, initial SL, quantity ceiling, estimated stop risk at that ceiling, valid sessions and current watchlist status. These are SQL terms, not a broker order or a promise that the quantity will fill. Actual entry size still obeys cash and risk rules. The separate compact publication/addition outbox notifications are unchanged.

Each Telegram `/watchlist` command keeps its original receipt for the reply and derives a separate, stable watchlist invocation ID. Reusing a command receipt as a budget-admission ID would collide with its already-stored SQL activity; retrying the same command still must not admit another paid attempt. Failure replies identify a safe category (authentication, reservation/context, screen budget, model response or API availability), without copying private model/provider diagnostics.

The first model pass returns a schema-constrained ordered list of ticker strings, strongest first. It does not need to return unused comparison/verification prose or numeric ranks. The runner still rejects duplicates, more than ten finalists, or any symbol outside the supplied screen, and the final chart/selection checks remain unchanged. Schema overhead is included in the token-cost ceiling. Validation failures identify the rejected rule/position or text lengths without logging the private model reply; a metered but invalid reply is not automatically retried.

For an operator-only, read-only first-pass budget check in the gateway console, run `python -IB /opt/marketedge/aca/gateway.py manual us readiness` (or `india`). This checks the verified screen and reports its candidate count, token-cost ceilings and budget readiness; it neither reserves a budget nor calls a model. It does not guarantee that a later model call, deep review, save or Telegram delivery will succeed.

Deploy the compatible API before the updated gateway image. Older gateways can still send without run metadata; a new gateway against an older API can save its watchlist but have the notification rejected as an unknown request field. Check the run's notification receipt before retrying a watchlist workflow.

## Paper run notifications

Paper summaries use the same bold section headings and ticker blocks. For example (illustrative, abbreviated):

```text
[US Swing]

Paper Swing run
Session: 2026-11-30
Slot: morning
Run: <committed run ID>
Completed candle ending: 2026-11-30 10:00 -05:00

Entries (1)

AAPL
Quantity: 3
Price: 101.00
Initial SL: 95.00
Reason: entry band met

Exits (0)
None.

SL updates (0)
None.

Current positions after run (1)

AAPL
long 3
Entry: 101.00
Mark: 101.00
SL: 95.00
Unrealized P&L: 0.00 (USD)
Risk: USD 18.588
Mark at: 2026-11-30 10:00 -05:00

Portfolio totals
Cash: USD 1000.00
Equity at last recorded marks: USD 1303.00
Unrealized P&L: 0.00 (USD)
Realized P&L this run: 0.00 (USD)
Total defined open risk: USD 18.588 (1.43% of marked equity)

PAPER only
```

Exits, stop changes, watchlist changes and blocked actions appear in their own sections when present. Missing marks, equity and undefined risk remain explicitly unavailable, not invented zeros. Full messages retain the risk disclaimer. Native API sends and the optional standalone outbox listener both preserve the same bold entities and spacing; old queued plain-text messages remain plain text.

Committed paper evaluations include the run/session and completed-candle time in the market's timezone; each entry's quantity, fill and initial SL; exits with price, prior SL, realized P&L and reason; SL changes with old/new levels; and skipped/blocked setups. They also list **positions after the run**, including entry, latest saved mark/time, current SL, unrealized P&L and risk, plus cash and marked equity.

**Total defined open risk** sums each open position's existing risk model: Swing entry cost less estimated proceeds at its current SL, including fees and floored at zero per position. A protected profit never offsets another position's risk. Non-Swing long positions use reserved capital; unbounded/undefined short risk is explicitly identified and is not assigned a numeric zero. Risk percentage uses equity at the last recorded marks and is unavailable if marks/equity are missing or total risk is unbounded. These are estimates, not protection against gaps or slippage.

The snapshot is captured in the paper transaction after fills/stops/cash changes, so newly opened positions appear and exited positions leave the current-position list. Same-candle replays do not enqueue another notification. Missing/stale marks are labelled rather than presented as fresh prices.

Long watchlist messages are split into numbered Telegram-safe parts; long paper receipts use numbered parts within the existing 1,600-character SQL outbox limit. Every part preserves the verified topic binding and has its own delivery receipt. Partial/unconfirmed delivery is not an instruction to rerun trading. No schema migration or extra trading permission is required.

The bound owner gateway can explicitly retry only the saved notification with
`POST /api/portfolios/{id}/agent/paper-notifications/{runId}/deliver` (no body or query).
This operation reads the original paper receipt and its existing outbox parts; it does not
evaluate a candle, fetch prices, create a new message snapshot or change trades. It works
after the market closes or scheduling is disabled, but still requires the original enabled
bot/topic binding and trade-notification setting. Confirmed parts are not resent; uncertain
parts and active claims are not reset or stolen. Legacy receipts without embedded delivery
IDs can use only their existing, canonically identified outbox parts. A missing original
notification is an error, not permission to fabricate one.

## Connecting a test group for inbound commands and automatic notifications

For the Azure replica-local owner gateway, model chat and a watchlist in a Telegram topic are separate checks. First connect [the gateway model and planner](claw-container-access.md) using direct ACA secrets if desired. The current restricted transport validates a gateway with **only** the Telegram aliases: the owner gateway that also exposes `india_swing` and `us_swing` is not that gateway. Provision a separate restricted pairing/gateway or a reviewed integration before enabling an Azure listener; do not weaken the allowlist or give the bot the owner's dashboard token.

Once linked and bound, `/status@YourBotName` in that topic asks for the accepted watchlist again; `/preview@YourBotName` requests a new **unpublished**, approval-gated preview subject to the existing budget and cooldown. A browser chat response is not automatically forwarded to Telegram. Outbox notifications are for selected committed events, not every question or replay of an existing plan.

1. Create a Telegram bot with [BotFather](https://core.telegram.org/bots/features#botfather), add it to your private supergroup, and create one forum topic per portfolio. Keep group privacy mode on. The bot needs permission to post in those topics, not ownership of the group.
2. In the signed-in portfolio settings, configure the bot, link your own Telegram account and verify each topic before enabling delivery. Enter the token only in the write-only credential field. Do not paste it into Claw chat, a tool call, a shell command, or a test fixture.
3. Run **one** outbound listener for that bot beside Claw. Do not configure another Telegram poller or a webhook on the same token. Keep the paired gateway on loopback; long polling needs outbound connectivity, not a public inbound port. Keep the local listener and scheduled runner running if you want unattended updates. If they go offline, consult MarketEdge's connection/delivery and job status before retrying anything.
4. Enable each verified topic in MarketEdge, choose the receipts it should receive, and send a test notification per topic. Check the test status; **queued** does not mean **delivered**. Use `/status@YourBotName`, `/ask@YourBotName <question>`, `/preview@YourBotName`, or reply to a bot message **in the intended topic**. A privacy-enabled bot cannot be assumed to receive every ordinary message typed into a group; see the [Telegram bot FAQ](https://core.telegram.org/bots/faq#what-messages-will-my-bot-get).
5. Only after those checks, separately enable the desired paper schedule. The local executor needs its existing `Portfolio.Execute` role, portfolio grant, and allowed data source; connecting Telegram does not authorize or unblock trading.

For the local service, use the [restricted Telegram gateway setup](../src/MarketEdge.Claw/telegram/gateway.md) and [listener configuration template](../src/MarketEdge.Claw/telegram/transport.example.json). Start `python -IB daemon.py <absolute-protected-config-path>` from the installed listener directory under its dedicated service identity. Do not mount the paired owner's gateway credentials or reuse its gateway port. The [unattended worker guide](./unattended-paper-schedule.md) covers the separate planner/executor processes.

## Activating the private ACA sidecar

The primary ACA deployment installs **only the gateway**. Do not redeploy its bootstrap over a handed-off app. [Enable-ClawContainerTelegram.ps1](../deploy/Enable-ClawContainerTelegram.ps1) has two separate cutovers: first project credentials into the existing `gateway` **without a worker**; only after the owner has signed in, paired, and approved use of the bot, add `telegram` to the same replica. The edge listens on **8080**; the paired client connects **only to `127.0.0.1:42641`**. Both cutovers require ingress disabled. The parent owns publishing, closing, and re-verifying owner-only access; this script never changes ingress or auth.

**One-time operator handoff.** Inventory and prepare offline first. Pairing, provisioning secrets/grants, cutover, linking and test delivery are separate live actions; do not perform any until the parent authorizes that action. Keep credential values out of the repository, shell args/history, chat, logs and public output.

### A. Inspect the gateway without opening credentials

First get the parent's **healthy, single-writer-safe private revision name** and immutable **gateway manifest digest**. A healthy TCP probe alone is not clearance to use shared state. Stop here while the parent is resolving stale-writer safety. `MARKETEDGE_ACA_OWNER_OID=6d3713e2-24d1-4bca-bc0b-2b1b544383a9` and `MARKETEDGE_ACA_TENANT_ID=d526fa6e-1799-4b62-b774-984a64102a2d` stay on `gateway`.

1. Run the read-only plans **before staging secrets**. They refuse an implicit all-secret volume, a partial projection, an overlapping mount, a worker, or enabled ingress:

   ```powershell
   $gatewayOnly = @{ExpectedRevision=$healthyPrivateRevision; GatewayDigest=$gatewayManifestDigest}
   .\deploy\Enable-ClawContainerTelegram.ps1 @gatewayOnly -Mode PlanSecrets
   .\deploy\Enable-ClawContainerTelegram.ps1 @gatewayOnly -Mode PlanGatewayMount
   ```

2. `PlanSecrets` reports one of these outcomes by metadata only. It never prompts for, resolves, or verifies a credential:

   | Outcome | Next step |
   |---|---|
   | `CreateFive` (empty app secret array) | Preferred clean-install path: **do not stage two inline secrets first.** Have the owner sign in and pair on the healthy gateway-only revision before the protected five-name write in B. Pairing itself is not a planner/model call. |
   | `KeepTwoPinned` | Existing native `planner-client-secret` and `foundry-api-key` are explicit, version-pinned Key Vault references. Staging preserves their exact URL and identity; no vault access/RBAC changes. |
   | `AlreadyStaged` | The five names exist. Skip staging. This is not a claim that the credentials or grants are valid. |
   | Refused (partial inline, unknown name, unsafe mount, etc.) | Stop. Do not erase existing secrets or run `listSecrets`. ACA updates the secret array as a whole; the helper will not reconstruct unknown values. For an existing inline gateway pair, only the secret-owning administrator can reconcile the five-name set via the approved protected workflow. |

   The gateway expects the following two raw secret values (not JSON). Do not regenerate them, recover a general-purpose key, or enable Key Vault access on the app:

   | ACA secret reference / filename | What the gateway expects |
   |---|---|
   | `planner-client-secret` | Client secret for the native gateway planner application `31a501e5-2ddd-4fba-ad6c-6ca63d5587cc` in the tenant above; existing `Portfolio.Plan` role and can-plan grants on the India/US paper portfolios, no execute/position grants |
   | `foundry-api-key` | Approved provider key for the gateway's configured Foundry endpoint/model (`gpt-6-sol`); not a transport, bot or settings-planner credential |

3. If both native secrets are already present, the parent may authorize the gateway-only mount now. Otherwise defer it until B.5. `.\deploy\Enable-ClawContainerTelegram.ps1 @gatewayOnly -Mode PrepareGatewayMount -ParentGo` preserves data/fence mounts, image and entrypoint and projects just those two filenames under `/mnt/claw-gateway-secrets`. Check the **new** private ready revision and that both files are nonempty/readable by UID `65534` (`test -s` and `test -r`, without printing contents). No worker is installed and there is no bot call.

### B. Owner sign-in, pairing and listener activation

1. The parent independently verifies and publishes owner-only HTTPS access to the healthy **gateway-only** revision via [Set-ClawContainerAppAccess.ps1](../deploy/Set-ClawContainerAppAccess.ps1). **The actual owner signs in through Entra and completes their own native dashboard pairing.** Do not run a model/tool action just to prove pairing. If login or native pairing is not confirmed, stop; no sidecar yet. For the later sidecar cutover, get the parent-approved listener manifest digest from `marketedgeclawacr01.azurecr.io/marketedge/claw-gateway` built with the `aca-gateway` target including [aca_bootstrap.py](../src/MarketEdge.Claw/telegram/aca_bootstrap.py). The two images may use the same digest.
2. Verify two dedicated application identities in that tenant, for API app `46dd4800-5daf-4625-a493-94607daeba42`. The listener has **only** `Portfolio.Telegram.Transport`. Its **service principal object ID** must be in the API's transport-to-owner mapping described below; it has no portfolio agent grants. The separate settings planner has **only** `Portfolio.Plan` and can-plan grants only on India `0cc8d4e0-b32f-4008-a30c-49e0920f3e62` and US `e415ea48-a5ab-4759-a004-95be7bfe63c8`, no execute/position/scheduling grants. Use the **application (client) IDs** in the secret JSON, not the object IDs. Don't reuse the gateway planner, executor, owner login, or a worker identity. This workflow does not create identities, keys or grants.
3. After owner pairing and approval, use a protected, non-recorded operator session on the native gateway. Generate a **new additional-device** pairing code (`zeroclaw --config-dir /zeroclaw-data/.zeroclaw gateway get-paircode --new --host 127.0.0.1 --port 42641 --json`, capture privately; **not** `--rotate`). Exchange it once on native loopback with `POST /api/pair`, JSON fields `code`, `device_name` (`marketedge-telegram`), `device_type` (`listener`). Require `paired: true` and `persisted: true`. Transfer only the returned bearer to the protected ACA secret input via an approved private handoff; never print the response in logs, reuse a dashboard token, or pass either credential to a CLI. Record the device ID privately for individual revocation. If there is no approved secure handoff, **stop with the listener absent**; do not broaden identity access or expose the native port to automate this. In pinned ZeroClaw this is a **device bearer for a restricted gateway**, not a fine-grained API-role token.
4. The parent closes ingress and approves an exclusive change window. Re-read the current private ready revision for `$gatewayOnly.ExpectedRevision`. Use a trusted operator PowerShell without debugging, parameter tracing, request-body capture, or process dumps. Stage credentials **without** changing the replica template, mount, access, or revision:

   ```powershell
   $clients = @{TransportClientId=$transportAppId; SettingsPlannerClientId=$settingsPlannerAppId}
   .\deploy\Enable-ClawContainerTelegram.ps1 @gatewayOnly -Mode PlanSecrets
   # CreateFive: use these optional switches only if the existing sources are approved for this installation.
   .\deploy\Enable-ClawContainerTelegram.ps1 @gatewayOnly @clients -Mode StageSecrets `
       -UseProductionPlannerCredential -UseClawFoundryEnvironment -ParentGo -OwnerSignedInAndPaired
   ```

   `-UseProductionPlannerCredential` opens only the Windows current-user DPAPI `PSCredential` at `%LOCALAPPDATA%\MarketEdge\Claw\production-planner.credential.xml`; the client ID, private ACL and local path must match. `-UseClawFoundryEnvironment` selects only the operator's existing **process** `MARKETEDGE_FOUNDRY_API_KEY`, after checking `MARKETEDGE_FOUNDRY_ENDPOINT` exactly matches the approved Claw Responses URI. Omit a switch for hidden input instead. There is no auto-discovery, fallback to another credential, or reading another app's settings. For `KeepTwoPinned`, omit both switches; the two existing references are copied unchanged, not resolved.

   The helper prompts privately for the raw **transport client secret**, **settings-planner client secret**, and **new listener device bearer**. It packages the first two with the nonsecret client IDs, rejects malformed or duplicated inputs, rechecks the exact ready private gateway **after** input, then sends one HTTPS ARM PATCH with the fixed secret array. No credentials in argv, files or outputs, no CLI `--secrets`, `listSecrets`, and no template change. If input collection, drift, or write/read-back fails, stop and inspect **metadata** privately; do not retry an uncertain write blindly.

   | ACA secret name | Contents (strict; no extra or duplicate keys) |
   |---|---|
   | `tg-listener-workload` | JSON object with `clientId` (canonical lowercase UUID) and `clientSecret` for the transport |
   | `tg-settings-planner` | Same two fields, for the distinct settings planner |
   | `tg-gateway-pair` | The new listener device's paired bearer, not a pairing code |

   **The bot is already saved upstream. Do not enter it again.** No BotFather token, Foundry key, owner cookie, session/access token, topic ID, destination, custom endpoint or file path is accepted by the listener. It obtains the bot from the existing owner-bound API session only after gateway attestation and both `telegram_get_settings` reads.
5. If deferred, perform A.3 now (new private maintenance GO). On the **post-mount** gateway, review the actual authenticated effective config, native paths/argv, market/portfolio bindings, exact allowed tools and `always_ask` for preview. Hash the independently reviewed config using [the fingerprint procedure](../src/MarketEdge.Claw/telegram/gateway.md). Do not trust-on-first-use or hash the old template.
6. Confirm no other poller or webhook; stop any old transport and allow its 120-second lease to expire. Have the owner approve **full activation**: the listener can process eligible incoming commands and **already queued** deliveries. There is no enrollment-only mode. Re-read the current healthy revision name while ingress is still disabled; do **not** reuse the revision from before mount preparation. Run:

   ```powershell
   $approved = @{
       ExpectedRevision = $readyRevision
       GatewayDigest = $gatewayManifestDigest   # sha256:...
       ListenerDigest = $listenerManifestDigest # sha256:...
       ReviewedConfigSha256 = $reviewedHash    # no sha256: prefix
   }
   .\deploy\Enable-ClawContainerTelegram.ps1 @approved -Mode Plan
   # Only after actual owner login/pairing, owner consent and parent GO on this revision:
   .\deploy\Enable-ClawContainerTelegram.ps1 @approved -Mode Enable -ParentGo -OwnerSignedInAndPaired
   ```

   `-OwnerSignedInAndPaired` is a human attestation, **not** a substitute for successful login/pairing. The script cannot prove a browser login from ARM metadata. `Plan` is read-only. `Enable` stops/drains before changing the template (single revision mode alone is **not** a writer fence), preserves the complete gateway container, and adds **0.25 vCPU / 0.5 GiB**. It does not PUT/create an app, alter ingress, identities, mounts, scale or access policy. It checks read-back and both containers in the same ready replica. The parent may then re-verify and republish the approved owner-only access route for the new revision. If interrupted after stop/PATCH, inspect status privately and hand recovery to the parent; do not recreate the app, break locks, clear state, or start an old and a new writer. A second run against the **new** ready revision is a no-op only for an exact match.
7. In signed-in portfolio settings, watch `heartbeatAt` **advance on successive refreshes** (normally each long-poll cycle, lease valid for 120 seconds). ACA Ready alone does not prove a bot session, a valid bot identity, or delivery. Request an **owner** challenge and send `/link CODE` in the bot's private DM. Refresh, request a separate **topic** challenge per portfolio, and send `/bind@YourBotName CODE` in its intended non-General forum topic. Verify linked sender, group and topic in settings. Enable each verified route explicitly; only then request one owner-authorized test and check **delivered**, not just queued. Do not run `/preview` or a trade to test readiness.

The bootstrap uses the image's UID/GID `65534:65534`, a fresh `0700` directory on local `/dev/shm` tmpfs, and a `0600` daemon config that is unlinked after parsing. There is **no** sidecar Azure Files, gateway-data or credential volume. Each process has a fresh listener ID; authoritative progress lives in MarketEdge SQL (`NextOffset`, bot version and lease). Intake checkpoints the offset under that lease **before** dispatching a proof, acknowledgement, model turn or other side effect. A new replica restores from the session's SQL cursor; unconfirmed updates can be received again but have not been dispatched. A crash *after* checkpoint can drop a question rather than replay it. Local SQLite is only private scratch for that process; short cooldowns and pending confirmations do not survive restart. Outbox send/uncertain state remains server-side. Never share, copy, or reset a SQLite file between replicas.

For an offline staging rehearsal, run [the mocked ARM dry-run/cutover test](../deploy/Test-ClawContainerTelegram.ps1) and [the synthetic credential-source test](../deploy/tests/Test-ClawTelegramSecretSources.ps1). Neither uses the operator's actual credentials or Azure. For the listener, run `python -B -m unittest discover -s src/MarketEdge.Claw/telegram` and [the pinned gateway test](../src/MarketEdge.Claw/telegram/test-pinned-gateway.ps1). To exercise the Linux permissions test with an already-built, locally available ACA image:

```powershell
$fixtures = (Resolve-Path .\src\MarketEdge.Claw\telegram).Path
docker run --rm --pull never --network none --read-only --cap-drop ALL --security-opt no-new-privileges `
    -e TMPDIR=/dev/shm --mount "type=bind,source=$fixtures,target=/fixtures,readonly" `
    --entrypoint /usr/local/bin/python $localAcaImage -IB -m unittest discover -s /fixtures
```

## Exercising a test portfolio

1. In its paired owner Claw chat, request **“Prepare and publish the next watchlist; show the receipt.”** On an existing plan this replays, without a duplicate notification. Use a fresh test portfolio/session to check first publication.
2. Ask **“Run a force preview and show me the proposed picks and saved proposal ID. Do not publish.”** After reviewing, explicitly request **“Approve and add MANKIND from proposal `<id>`; keep CUPID and show the resulting watchlist.”** Use the actual ticker and ID returned on this run. Repeating the same add should return the same receipt, not a second message.
3. Use an authorized paper Swing action in its paired chat to check a closed-market result, or test a fill in an isolated portfolio in a verified open window. Confirm the committed receipt in MarketEdge and its **one** notification in the right topic. Separate from interactive testing, the unattended workers must not require Telegram or a human confirmation to commit scheduled runs.
4. For an offline rehearsal, [the owner paper delivery smoke](../scripts/Test-LocalOwnerPaperDelivery.ps1) exercises the real MarketEdge services on disposable SQL and routes the resulting messages through the local listener to a mock Bot API. [The gateway fixture](../src/MarketEdge.Claw/telegram/test-pinned-gateway.ps1) exercises the pinned gateway separately without production credentials.

## API identity and enrollment

The transport requires a separate application identity with `Portfolio.Telegram.Transport`,
not a planner/executor or delegated user token. Set
`Portfolios:Telegram:Transports:{tenant-object-id}:{transport-principal-object-id}` to the
directory **owner object ID** that this instance may serve. On Azure App Service use `__`
between sections and 32 hexadecimal characters (no hyphens) for both GUIDs in the
setting **name**; the owner GUID **value** can retain its hyphens. No client-supplied owner or
integration ID selects the bot. Use a dedicated random 32-byte base64 secret at
`Portfolios:Telegram:TokenKey`, supplied by the deployment secret store (not the Kite key).
Require HTTPS for the API, use the transport credential only in the trusted listener, and
disable HTTP body logging/capture on these paths. Do not write tokens, private challenges
or incoming message contents to logs. Back up the encryption key securely; losing it
requires entering a new bot token. Bot-token rotation is not encryption-key rotation.

| Caller | Endpoint | Purpose |
|---|---|---|
| Signed-in owner | `GET` / `PUT /api/portfolios/{id}/telegram/settings` | Read flags and identifiers only. Write `botVersion`, `routeVersion`, `enabled`, `notifyPlans`, `notifyTrades`, and optional write-only `token`. |
| Signed-in owner | `POST /api/portfolios/{id}/telegram/challenge` | Send `kind: "owner"` or `"topic"` and current versions. Returns `kind`, one-use `code`, `expiresAt`; expires after 10 minutes. |
| Signed-in owner | `POST /api/portfolios/{id}/telegram/test` / `GET .../deliveries` | Queue an idempotent test with `requestId`; inspect pending/failed/uncertain counts and last success. |
| Granted planner | `GET /api/portfolios/{id}/agent/telegram/settings` | Only `portfolioId, market, agentAlias, enabled, revision, chatId, topicId`; destination is null when disabled. |
| Allowlisted transport | `POST /api/telegram/transport/session` | Start/renew the single listener lease using `listenerId`. Only this response contains the token; never expose this endpoint as a model tool. |
| Same transport | `POST /api/telegram/transport/heartbeat` | Send `listenerId, botVersion` and optional monotonic `nextOffset`. Returns enabled routes and linked sender, never the token. Heartbeat regularly; lease expires after 120 seconds. |
| Same transport | `POST /api/telegram/transport/verify` | Forward only a validated `/link` or `/bind` proof: `listenerId, botVersion, code, senderId, chatId, messageThreadId, chatType, isForum`. Sender/chat IDs are canonical decimal strings. |
| Same transport | `POST /api/telegram/transport/outbox/claim`, then `.../outbox/{deliveryId}/begin` | A claim is not permission to send. A successful begin returns `portfolioId, routeVersion, chatId, messageThreadId, botVersion, text` from the queued receipt. Immediately before sending, require all identifiers and versions to match the currently authorized topic for that portfolio. |

Use `/link CODE` in the bot's private chat and `/bind@YourBotName CODE` in the intended
non-General forum topic. Only that private sender can bind topics, and the same topic
cannot be claimed by two portfolios. Binding leaves delivery **off** until the owner
enables it. Changing the link or rotating the credential invalidates outstanding codes,
leases and bindings across the owner's portfolios. Refresh settings on `409`; don't
replay an old destination or treat an unverified setup as enabled.

The listener cursor is durable per bot. After **seven days without an increase** in
`nextOffset`, the next session or heartbeat returns zero so polling can accept Telegram's
new update IDs. Repeating the same offset does not extend that window. Rotating a token
for the same numeric bot ID preserves the cursor; replacing the bot starts it at zero.

## Expected results

- **Published or added** is based on a committed MarketEdge receipt. **Preview** means proposed picks only; it is never an order or the accepted list.
- A new scheduled watchlist or completed Swing run posts to its portfolio's topic. On a committed no-action run the message says so. A skipped closed-market evaluation does not claim a fill or a new committed run.
- Native paper automations send their queued summaries directly through the API, without the legacy listener. They still require an enabled verified linked topic with trade notifications enabled. The native JSON receipt reports `telegram.status` and `telegram.sent`; paper execution success alone does not confirm message delivery.
- A replay may answer the requester, but does not rebroadcast an old event. Delivery failure is not a planning or trading failure: retry the **message**, never the model run or paper tick. An uncertain Telegram response should be checked rather than sent again blindly.
- Unlinked senders, messages outside the verified topics and expired confirmations do not invoke a paid preview or a trade. Disable or rebind the route to stop new delivery; do not reuse queued messages as notifications for another destination.
