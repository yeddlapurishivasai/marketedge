# Long Swing shadow and PAPER runners

The `prompt`, `check` and `mcp` commands are the **offline, read-only shadow** runner. They use local JSON and only write to stdout/stderr; they never use network clients or credentials. The separate opt-in `paper-mcp` and `paper-monitor` commands use the PAPER API described below.

## Run locally

From `src\MarketEdge.Claw` with Rust/Cargo installed:

```powershell
cargo test --locked
cargo run --locked -- prompt .\examples\india-context.json
cargo run --locked -- check .\examples\india-context.json .\examples\india-selection.json .\examples\india-morning.json
cargo run --locked -- check .\examples\india-context.json - .\examples\india-morning.json
```

The examples are synthetic. `prompt` prints a model prompt with portfolio context and one compact JSON line per eligible candidate; it does not call a model. `check` takes a reply in the prompt's JSON format and a slot observation file. The reply in `examples` is prewritten, not a model result. Pass `-` to check protection without a selection. An invalid reply disables planned entries while existing stops are still checked, and `planError` in the report explains why.

Both markets use the supplied session's open +30 minutes and close −30 minutes. Regular sessions give 09:45/15:00 Kolkata time and 10:00/15:30 New York time; a US 13:00 close gives a 12:30 check. The five-minute window includes the scheduled instant but not its end. Fixtures do not verify a live feed or exchange calendar.

## Offline MCP handoff

From `src\MarketEdge.Claw`, build the Windows executable and launch it as a stdio subprocess of an MCP client:

```powershell
cargo build --locked
.\target\debug\marketedge-swing-shadow.exe mcp .\examples\india-context.json
```

For the Windows GNU Rust toolchain, make sure a matching MinGW `dlltool.exe` and assembler are available. If Rust picks an incomplete bundled `dlltool`, point `RUSTFLAGS` at the matching tool with `-C dlltool=<absolute path>`.

Use an absolute local context path if the client's working directory differs. The server reads and validates the export once, before accepting requests; restart it to use another snapshot. Stdout carries only MCP messages, and startup errors go to stderr. There is no HTTP listener.

| Tool | Arguments | Result |
|---|---|---|
| `swing_get_prompt` | None (`{}` or omitted) | Text identical to CLI `prompt`, including portfolio context and eligible candidates. |
| `swing_validate_reply` | `{"reply":"<raw selection JSON>"}` | `valid: true` and snapshot, portfolio, and target-session IDs, or `valid: false` and a reason (`isError: true`). This is planning validation, not authorization to execute. |

The reply input is raw JSON text, not Markdown, and is limited to 2,000,000 UTF-8 bytes. Neither tool accepts a file path, quote, or slot observation; neither writes state or invokes a model. `cargo test --locked --test mcp_stdio` launches the executable with a synthetic export and tests initialization, tool discovery and calls, rejected replies, and startup snapshot binding. The [rollout guide](../../docs/ai-portfolio-rollout.md) also documents a container smoke test that uses the actual pinned ZeroClaw binary with a mock model.

## Input boundaries

- The context declares whether its read-side prerequisites are ready. `technicalHit`/`fundamentalHit` distinguish true, false and unknown (`null`). If ready, the model can select only Stage 2 candidates with at least one affirmative scanner result and no existing holding or expired watchlist item.
- Candles are completed daily OHLCV in execution price basis, in ascending session order, with up to 60 bars. A shorter history is explicitly flagged. The producer must supply moving averages calculated from sufficient history; the runner does not derive SMA200 from the displayed window. Over-budget prompt generation fails explicitly rather than silently dropping candidates.
- A selection is bound to the context's snapshot, portfolio and target session. An entry needs an observed price inside an inclusive trigger/maximum band and a supplied confirmed swing-low reference. The runner caps whole-share quantity by the AI's ceiling, available cash and the 2% equity-risk rule. Costs are a deliberately simple per-share/per-side fixture assumption, not a broker fee model.
- Observations declare their source, observation time, price and usability. The slot file sets source-specific freshness limits. These are replay inputs, not verified provider evidence. A current Mixed or Caution regime allows one at-risk Swing position. A current Risk Off exits priced Swing holdings and blocks all entries, even without a plan; an unverified regime blocks new entries but leaves ordinary protection in place.
- Each `check` is an independent simulation with hypothetical outcomes ordered as protection first, entries second. To replay sequentially, supply the refreshed holdings and cash as the next input. The report does not apply the proposed state changes. The watchlist deadline comes from the context; this prototype does not manage item identities or calculate the ten-session lifetime.
- The planner requires a comparative `entryThesis` for every new pick. Only the first-ranked setup can nominate a specific review-eligible holding (`replacement.positionId` and `reason`). The portfolio's total Swing slot cap counts protected holdings, independently of the regime's at-risk slots. In offline shadow mode `requires_server_rotation_check` is a skip, **not** a projected sale. Only the authorized MarketEdge Swing tick checks the actual five-session age, fresh marks, stall threshold and size after fees and commits an exit and its funded replacement atomically.

Do not use manual fixture readiness or quote flags as authority for PAPER fills.

## Local PAPER integration

`paper-telegram-settings-mcp` is a separate, read-only stdio process bound to one portfolio and market. Its sole tool, `telegram_get_settings {}`, calls the authenticated portfolio's `/agent/telegram/settings` endpoint afresh. It does not expose a bot token, arbitrary send target, or planning/execution tools. Keep the privileged Telegram listener identity separate from the planner. See [Telegram setup and routing](../../docs/telegram-paper-portfolios.md).

### Provision a paired owner watchlist profile (opt-in)

From the repository root, render a **new, credential-free** ZeroClaw 0.9 config:

```powershell
python -B .\scripts\local-claw-swing\watchlist_profile.py --market india --profile paired-interactive --enable-paired-interactive --include-telegram-settings-reader --output .\india-paired.toml
```

Use `--market us` for the separate US binding. Omitting `--profile` produces status-only policy. The generator never reads an existing config, overwrites a file, obtains a credential, starts a gateway or grants application rights. The generated default agent has no tools. The selected owner alias (e.g. `india_swing_paired_interactive`) is loopback-only, requires pairing, has no external channels/delegates, and has scheduling disabled.

| Profile | Planner command | Available watchlist operations |
|---|---|---|
| `status`, `telegram`, `scheduled` | `paper-mcp` | Status only. No chat publish, add, or paid preview. |
| `restricted-preview` | `paper-mcp` + `MARKETEDGE_PAPER_CHAT_PREVIEW=1` | Status and separately confirmed, unpublished force preview; no prepare or add. This is the maximum planner catalog for an explicitly enabled restricted preview bridge. |
| `paired-interactive` | `paper-paired-mcp` + `MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST=1` | Status, force preview, normal prepare/publish, and approve-and-add. Each paid or state-changing operation is in the matching profile's `always_ask`, **never** `auto_approve`. |

`paper_prepare_watchlist {"mode":"prepare"}` can publish a normal plan or replay an accepted one. `paper_approve_and_add` separately requires a saved `proposalId` and explicit `tickers`; a preview, a confirmation to prepare, or an earlier approval is **not** permission to add. If a prompt is denied, expires, or can't be delivered, stop; no fallback through another channel. Never enable both planner environment switches. Restricted profiles exclude both privileged names in addition to using a child that cannot dispatch them. Nightly prepare continues via the guarded **direct runner**, not through the paired chat.

A saved proposal belongs to one **portfolio, planner principal and accepted plan**. To approve a proposal saved by the restricted Telegram preview, bind its paired child to the **same granted planner application identity for that portfolio**. Do not substitute an executor, listener or different planner. Keep the two children, commands, profiles, recipients and tool grants separate; sharing the planner principal does not give Telegram the add tool. If the save response was lost or ambiguous, do **not** rerun inference. Recover the existing proposal ID from a verified receipt or authoritative record; if it cannot be verified, stop without adding anything.

The optional settings reader is `marketedge_<market>_settings__telegram_get_settings` in a separate child/bundle entry, with its own per-portfolio read scope. It needs no Foundry key, Telegram credential, listener identity, or executor identity. It neither edits destinations nor sends messages.

Before any *separately approved* installation, provision each market/ingress in an isolated gateway root and private volume; don't merge this template into a shared Telegram/scheduled daemon, route messages to an owner alias, or reuse its pairing. Supply only the matching planner/API binding to each child through the gateway's protected secret mechanism. Paid planner children also need the approved `MARKETEDGE_FOUNDRY_MODEL`, `MARKETEDGE_FOUNDRY_ENDPOINT`, and `MARKETEDGE_FOUNDRY_API_KEY`. Don't put keys in generated TOML, pass them on command lines, or grant credentials to the whole container. Mount the matching verified binary/skills at the paths in the template. The template is intentionally **not credentialed or runnable as a production deployment**. Existing pilots and their roles/approvals are unchanged.

Offline checks: `python -B .\scripts\tests\test_watchlist_profiles.py`. With locally built planner and pinned gateway/Python fixture images, run `.\scripts\tests\Test-WatchlistProfiles.ps1 -PlannerImage <candidate-image> -FixtureImage <fixture-image>`. It checks actual Rust `tools/list` for both markets and sends paired approval responses to inert markers only; it cannot reach Foundry, MarketEdge, Telegram or a live volume.

Use an isolated development or staging MarketEdge instance and database. These commands do not ship in the production deployment. On the development API, enable `Portfolios:Enabled` and Entra auth and grant exactly one of `Portfolio.Plan` or `Portfolio.Execute` to each dedicated application identity, with the corresponding portfolio grant. The API revalidates snapshots, sessions, observations, revisions, roles and grants, and is the only service that records PAPER state. The runner has no live order routes.

Build with `cargo build --locked` and run each mode in a **separate process environment**. The common configuration is:

| Variable | Value |
|---|---|
| `MARKETEDGE_PAPER_API_BASE` | Fixed development/staging API origin, e.g. `http://127.0.0.1:5062`. No path, query, credentials, or fragment. HTTP is accepted only for loopback; remote endpoints must use HTTPS. There is no default. |
| `MARKETEDGE_PAPER_PORTFOLIO_ID` | One portfolio UUID for this process. |
| `MARKETEDGE_PAPER_API_APP_ID` | The Entra API application UUID, not the caller's UUID. |
| `MARKETEDGE_PAPER_TENANT_ID` | Entra tenant UUID for `client-secret`. |

Set `MARKETEDGE_PAPER_PLAN_AUTH=client-secret`, `MARKETEDGE_PAPER_PLAN_CLIENT_ID` and `MARKETEDGE_PAPER_PLAN_CLIENT_SECRET` **only** for the planning process. Set `MARKETEDGE_PAPER_EXEC_AUTH=client-secret`, `MARKETEDGE_PAPER_EXEC_CLIENT_ID` and `MARKETEDGE_PAPER_EXEC_CLIENT_SECRET` **only** for the monitor. Use different identities, never grant both roles, and supply secrets through the launcher/secret store rather than the checked-in config, command line, or model prompt. Client-secret mode always requests `api://<API_APP_ID>/.default` from the fixed Entra tenant endpoint.

On an Azure host with IMDS, use `managed-identity` for the relevant `*_AUTH` variable. The corresponding `*_CLIENT_ID` selects a user-assigned managed identity; omit it for the host's system-assigned identity. This uses the fixed IMDS resource `api://<API_APP_ID>` with `Metadata: true`. No Azure CLI credential, token endpoint override, or App Service identity endpoint is used. Use a user-assigned identity per role or separate hosts; a shared system-assigned identity cannot isolate the two processes. Neither API nor token HTTP requests follow redirects or use ambient proxies.

### Planning with ZeroClaw

The native Markdown skills are available for review:

- [Long Swing planner](skills/long-swing-planner/SKILL.md) documents the two-pass watchlist workflow. `paper-plan-budgeted [YYYY-MM-DD]` is the direct planning command; the optional date is the intended completed exchange session, not the target session.
- `paper-plan-budgeted --force` tests fresh selection when the bound portfolio **already has** a plan for the target session. It returns an unpublished preview, never submits or reconciles, and cannot be combined with a scheduled date. The existing per-session budget still applies.
- [Long Swing entry check](skills/long-swing-entry-check/SKILL.md) is the follow-up for an accepted same-session watchlist during a scheduled window. It reports the check without placing trades; execution stays with the separate monitor.
- [Long Swing shadow review](skills/long-swing-shadow-review/SKILL.md) documents offline reply validation. It uses only the offline MCP tools, with the server named `shadow`.

These are instruction files, not tool grants. The [local gateway installer](../../scripts/Install-LocalClawSwingSkills.ps1) refreshes the market-specific watchlist and entry-check skills in the existing `marketedge_india` and `marketedge_us` bundles for `india_swing` and `us_swing`, respectively. It leaves the generic sources, tool bindings and scheduler unchanged. In a connected runner, assign each approved skill to the corresponding portfolio-bound agent workspace under `<install>/agents/<alias>/workspace/skills/<skill-name>/`; keep offline review separate. MarketEdge supplies each portfolio's preferences, while Rust and the API enforce data readiness and execution rules.

Pin the stock [ZeroClaw v0.9.0 release](https://github.com/zeroclaw-labs/zeroclaw/releases/tag/v0.9.0) (commit `6c78ba59bce6a3d5079cf0c0310488770e264ad4`); verify the release checksum for the binary you install. Merge [the example TOML](examples/zeroclaw-paper.v0.9.0.toml) into a dedicated per-portfolio ZeroClaw instance, set an approved model provider, and replace the executable path. The path is for a native Windows ZeroClaw process; if containerized, use a matching Linux runner inside the same container. The standby container is not preconfigured to execute it.

Use only the `marketedge_paper` MCP bundle for `paper_swing`; do not share the instance/workspace with another portfolio or expose monitor or feed credentials. `marketedge_paper__paper_get_context` returns current status. An operator can opt in to `marketedge_paper__paper_force_watchlist_preview` by setting `MARKETEDGE_PAPER_CHAT_PREVIEW=1`, an explicit market, and the protected Foundry configuration **on that child**. Keep the tool in the corresponding supervised agent's `allowed_tools` and `always_ask`, never `auto_approve`. It accepts only `{"mode":"force"}` and returns proposed picks, never an accepted plan. Neither the old caller-supplied chat submission path nor a schedule can invoke publication through this tool.

Configure the direct runner with `MARKETEDGE_PAPER_MARKET=india` or `us`, the planner identity above, `MARKETEDGE_FOUNDRY_MODEL=gpt-6-sol`, the matching Global Standard `MARKETEDGE_FOUNDRY_ENDPOINT` (Azure HTTPS `/openai/v1/responses`) and a protected `MARKETEDGE_FOUNDRY_API_KEY`. Normal preparation reconciles pending ideas; preview does not. By default both share one non-replayable MarketEdge spending allowance per portfolio/target ($0.13 target, $0.15 maximum). For an explicit manual retest the API can authorize a separate $0.20 one-use ticket scoped to the same accepted plan; Claw verifies the matching permit and never retries on its own. Chat invocation adds the outer model's own token cost. See the [pilot commands and billing assumptions](../../docs/ai-portfolio-rollout.md).

Schedule the planner after market hours in the exchange's named timezone; no manual session certification is required. You can also invoke it on demand without an executor. The planning command is a stdio server, not a scheduler. A planner-only server needs no execution credential; omit `MARKETEDGE_PAPER_POSITION_ACTIONS`. After changing tool configuration, restart the ZeroClaw agent session. The pinned runtime's stdio handoff is covered using synthetic context; a live authenticated planning handoff still requires a configured staging portfolio.

### Entry review with ZeroClaw

Use the [entry-review MCP template](examples/zeroclaw-entry-review.v0.9.0.toml) in a separate portfolio-bound agent environment and install `long-swing-entry-check` in its workspace. Its server, `paper-entry-mcp`, exposes only `marketedge_entries__paper_check_entries`. It uses the execution identity to read portfolio state and accepts no caller-supplied tickers or prices. It does not publish watchlists, submit ticks, or process Close requests. Do not bind the entry-review server to the production watchlist agent or either local pilot planner.

Run the entry review only after MarketEdge accepted the watchlist for the active session and the scheduled market window has opened. Use a strict per-run allowlist containing only `marketedge_entries__paper_check_entries`. The deterministic monitor, not the model or the entry-review tool, is responsible for submitting execution ticks.

### Optional PAPER position management on the same agent

Use **one bound agent per portfolio**. To add `paper_position` alongside planning tools, opt in on that portfolio's existing `paper-mcp` child. See the [combined local example](examples/zeroclaw-positions.v0.9.0.toml) and [shared position skill](skills/paper-position-fills/SKILL.md). For a positions-only workspace, use `paper-positions-mcp` **instead**, not a duplicate position server. A separate Swing-action child, if authorized, uses its own execution credentials. Neither position mode is a quote source or broker. No production config, credentials or grants are enabled.

Configure one MCP child per portfolio with the fixed API origin, API app ID, portfolio UUID, and `MARKETEDGE_PAPER_MARKET` (`india` or `us`). The UUID selects the API's immutable market; reads also check the returned currency. Supply `MARKETEDGE_PAPER_POSITIONS_AUTH` (`client-secret` or `managed-identity`) and `MARKETEDGE_PAPER_POSITIONS_CLIENT_ID` **to that child only**, using its own per-portfolio execution identity. Secret mode also needs `MARKETEDGE_PAPER_POSITIONS_CLIENT_SECRET` and `MARKETEDGE_PAPER_TENANT_ID`. There is no fallback to planner, monitor, or system-assigned credentials.

Set the child environment variable `MARKETEDGE_PAPER_POSITION_ACTIONS` to an exact comma-separated subset of `list,entry,update,close`. Omit it on a planner to leave the tool absent. An empty, wildcard or unrecognized value fails startup. The tool schema advertises only allowed actions; calls enforce the same policy before HTTP. All actions POST to `/api/portfolios/{boundId}/agent/position-actions`:

| `action` | Additional flat arguments |
|---|---|
| `list` | None. Returns cash and open positions. |
| `entry` | `requestId`, `symbol`, `instrumentType` (stock/option/future), `direction` (long/short), `quantity`, `contractMultiplier`, `price`, `observedAt`, `source`. |
| `update` | `positionId`, `requestId`, `price`, `observedAt`, `source`. Marks an open agent-origin position; does not fill or settle it. |
| `close` | Same fields as `update`; closes the entire agent-origin position. |

For example, set the child action allowlist to `list,update` to let one agent inspect and mark but not enter or close. Align the position identity's per-portfolio API grants with that policy. Keep `paper_position` supervised, not auto-approved, if any write is enabled. No call accepts a URL, portfolio, market, revision, or irrelevant fields; no write needs list permission.

Use `source: "simulated"` and the original timestamp with UTC offset. The API checks freshness and refuses stale marks. After a timeout, replay only the **same request ID and payload**; the API returns the original receipt or rejects conflicting reuse.

### Deterministic monitor

Supply the portfolio's MarketEdge execution credentials, then start `.\target\debug\marketedge-swing-shadow.exe paper-monitor`. For India, the owner's data default in [Broker Login](../../docs/broker-login.md) is the primary feed. Configure the [Yahoo feed helper](python/README.md) in the execution/observation process for the India fallback and the US primary feed. If the owner has not logged in or the broker cannot deliver the requested bar, the India adapter tries the same NSE symbol and window on Yahoo. It does not substitute a prior candle or disguise the source. Do not copy broker tokens to Claw; a fresh morning login restores broker priority without restarting the runner.

The monitor polls the bound portfolio's `/agent/state` every 15 seconds when idle but evaluates only at the two verified session-relative slots. There is no missed-slot catch-up or between-slot execution, even for queued Close requests. Every action run checks held symbols first, even with no watchlist or a blocked regime. A queued Close with no fresh mark remains pending.

Upgrade and restart older runner binaries before using an API that omits `portfolio.enabled` from agent state. The updated Long Swing monitor and entry check do not require or consult that field. Use observation-only mode when fills are not wanted; execution mode can open PAPER positions when the server checks pass.

Ticks use source-labelled (`zerodha`, `sahi` or `yahoo`) closes from the completed five-minute candle **ending at** `windowStart`, not download time. Prior-candle, stale, future and wrong-source marks cannot fill. Yahoo PAPER fills require the explicit API opt-in `Portfolios:AllowYahooFills` (default off). For offline verification use `cargo test --offline --locked` after dependencies are installed.

### One-shot Swing actions (optional, same agent)

Add a [dedicated MCP child to the same portfolio-bound agent](examples/zeroclaw-swing-action.v0.9.0.toml). Its `paper-swing-mcp` process requires `MARKETEDGE_PAPER_SWING_ACTIONS=1`, the same fixed portfolio/API binding, and dedicated MarketEdge execution credentials (`MARKETEDGE_PAPER_EXEC_CLIENT_ID`). India uses the selected broker first and the local Yahoo helper as backup; the US uses Yahoo directly. No broker orders or notifications are sent.

`paper_run_swing` accepts exactly `{"mode":"manual"}` or `{"mode":"scheduled","expectedSession":"YYYY-MM-DD","expectedSlot":"morning"}` (or `"afternoon"`). Use manual only for an explicit on-demand action during a verified open session after at least one full candle. Scheduled jobs compare their original date and slot against the current verified session and window; delayed jobs cannot switch slots, switch days or catch up. No portfolio, URL, clock, quote, ticker or scope argument. Execution remains subject to `/agent/tick`'s execution policy, grant, revision, verified calendar, current evidence/plan/regime, risk, source and fresh-mark checks. Entry review remains read-only.

For a completed evaluation the tool returns `{status, runId, session, windowStart, slot, revision, actions}`. `slot` is the winning run's `morning`, `afternoon` or `intraday`. Actions use `kind` (`entry`, `exit`, `stop_move` or `skip`), `reason` and, where applicable, `ticker`, `positionId`, `quantity`, `price`, `previousStop`, `stop`. MarketEdge commits the receipt with the fills, stops and ledger under a unique `(portfolio, verified session, windowStart)` key. Retries return `status:"already_processed"` with the original ID, revision and actions even with a new request ID or later portfolio revision. Only `processed` represents a new run; a future notifier should also persist a unique delivery key based on `runId`. On rejection or HTTP failure the tool returns an error, never a fabricated fill.
