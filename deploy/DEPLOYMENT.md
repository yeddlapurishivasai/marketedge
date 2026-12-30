# MarketEdge — Azure Deployment Guide

All scripts live in `deploy/` and default to the **`dr`** environment, so you can run
most of them with **no arguments**. Override any parameter to target a different env.

## Target resources (defaults)

| Resource | Value |
|----------|-------|
| Subscription | `5bfc6247-f6ee-4d64-8651-711aac18f8f0` (Visual Studio Enterprise with MSDN) |
| Resource Group | `market-edge-dr-rg-01` |
| SQL Server | `market-edge-dr-sql-server-01` (FQDN `…database.windows.net`) |
| SQL Database | `MarketEdge` |
| SQL Admin User | `sqladmin` |
| Storage Account | `marketedgedrsa01` |
| Storage Queue | `stage-analysis-jobs` |
| App Service Plan | `market-edge-dr-asp-01` |
| API App Service | `market-edge-dr-api-01` (also serves the React UI) |
| Python worker App Service | `market-edge-dr-worker-01` |
| Portfolio worker App Service | `market-edge-dr-portfolio-worker-01` |

## MarketEdge access and live execution

Back up SQL and the key ring, stop producers, and review the full DACPAC
report and script. A scalping-only package omits membership tables. Preserve
unrelated objects, indexes and constraints, ignore column order and disallow
table recreation/data loss. Review the new tables, filtered approval index
and changes allowing a single stop without a target on `ScalpProtection`.
Existing approvals without a selection version are not live permissions.

Configure **both** the API and portfolio worker with `AzureAd__TenantId` and
`MarketEdge__RootAdminObjectId` (GUIDs). Enable `AzureAd__Enabled=true` on the
API and follow [access setup](../docs/authentication.md#marketedge-access)
for manual grants by Entra object ID. The API no longer needs Microsoft Graph
`User.Read.All` for managing users. After upgrading, review any prior grant
before removing it if no other feature uses it. Verify the paper owner
is an active Admin. Grant the API SELECT/INSERT/UPDATE on `dbo.MarketEdgeUsers`,
INSERT on `dbo.MarketEdgeAccessChanges`, and the worker SELECT on users.
The API needs SELECT on the execution ledger, CRUD on `portfolio.ScalpSelections`
and INSERT/UPDATE on `portfolio.ScalpAuthorizations`. The worker needs
INSERT/SELECT on `portfolio.ScalpDecisions` for the daily checkpoint.

Release with live trading **off**. Verify shared paper access and isolation.
Do not enable a broker without approval for multi-user order routing, exchange
and feed entitlements, static egress registration, account permissions,
tested limits, stop placement/readback, manual-close procedures and monitored
recovery. Enable each broker independently:

- Production hosts require `Portfolios__Enabled` and `Portfolios__ScalpingEnabled`,
  the same key ring and matching `Portfolios__Live__` settings. Set explicit
  `PolicyVersion`, `MaxLots`, `MaxUnits` (within exchange freeze limits),
  `MaxEntries`, `MaxDebit` (INR), `MaxDailyLoss` (INR), `StopPercent`,
  `LimitOffset` (INR) and `EmergencyDiscountPercent`. Never infer stop amounts
  from the index. Change the policy version whenever changing policy.
- Maintain verified `portfolio.ExchangeSessions` rows and the scalping calendar.
  Ensure the worker can read selections, approvals and decisions and read/write
  the intents, orders, fills and protection ledger. Do not give the worker
  access to grant live permission.
- Zerodha requires `Portfolios__Live__ZerodhaVerified=true`. This enables
  verification of the single-leg GTT path only, not Sahi.
- For Sahi, deploy the DACPAC with nullable `ScalpAuthorizations.TargetPercent`.
  Set `Portfolios__Live__SahiAccountId` to the explicitly approved linked
  `BrokerAccounts.Id` GUID, not the broker's user ID. Sahi requires
  [one registered static IP per account](https://www.sahi.com/faq/trade-api/can-i-share-a-static-ip-with-family-colleagues-or-another-account).
  This deployment supports one Sahi trading account on its dedicated egress;
  other links remain data-only. Set `Portfolios__Live__SahiTargetPercent`
  explicitly alongside `StopPercent` and `LimitOffset`. No default TP is inferred.
  Verify NFO `M` permissions, IOC entry, DAY premium `SL-LMT`, conversion to
  `LMT` and restoration on the same order ID, partial fills, emergency policy
  and recovery with the broker before setting `Portfolios__Live__SahiVerified=true`.
  The target needs the worker, not the browser; no On Index or linked bracket
  API is assumed. The API and worker must agree on the account and policy.
- Only after verification set `Portfolios__Live__RegisteredEgress=true`.
  `Portfolios__Live__Enabled`
  controls new entries. To halt entries set this last switch false on both
  hosts. Keep verification, policy, key ring, worker and permissions in place
  for outstanding exposure. Reconcile positions and residual stops at the
  broker before stopping workers or reverting schema. See [Execution](../docs/broker-login.md#personal-execution-india-nifty-only).

## Paper portfolio worker

The portfolio worker has its own Linux Web App on `market-edge-dr-asp-01`,
alongside the API and Python worker. New Linux Web Apps no longer offer the
.NET 8 stack, so the app uses the .NET 10 host with a **self-contained .NET 8
linux-x64 package**. Do not force major runtime roll-forward. Rebuild and redeploy
for runtime patches. No Claw or API callback is required.

1. Stop old Claw cron jobs, agents, portfolio lane workers and Telegram listeners.
   Back up the database and existing ASP.NET Data Protection key ring. Do not
   delete portfolio history, bindings or old key material. For a fresh database
   use the full project. For an existing up-to-date portfolio schema, build the
   additive package with `.\deploy\build-portfolio-schema.ps1 -Azure` (omit
   `-Azure` for local SQL Server). Generate a `sqlpackage /Action:DeployReport`
   and `/Action:Script` against the intended database using the printed DACPAC.
   A new automation installation adds nine portfolio tables and their indexes
   and constraints. For the forced-review upgrade from the `stopped` release,
   use the scoped automation package with `DropObjectsNotInSource=False`,
   `DropConstraintsNotInSource=True`, `AllowTableRecreation=False` and
   `IncludeTransactionalScripts=True`. Verify the only dropped constraint is
   the old `(PortfolioId, Kind, Session, CandleEnd)` unique key on `WorkerJobs`.
   Expect `Attempt` defaulting to zero, the new attempt check and unique key,
   and the one-active-review index. Leaving the old key blocks all reruns.
   Deploy SQL, the attempt-aware worker, then API/UI, in that order. Review
   before `/Action:Publish`; reject unrelated changes, data loss, pre/post scripts
   or table rebuilding. Do not publish the baseline package. Repeat the report
   after deployment.
2. Mount the same **private, encrypted-at-rest**, persistent read/write directory
   into the API and portfolio worker only. Set `Portfolios__KeyDirectory` on both
   to the absolute mounted path. Copy the existing ring securely first, preserving
   former key protection and access to old certificates. Both hosts use the
   application name `MarketEdge.Brokers`. For certificate-wrapped keys also set
   `Portfolios__KeyCertificateThumbprint` and provision the certificate and
   private key to both hosts. Verify old logins decrypt before starting work.
   The API and worker protect broker, model and bot material separately; no
   credentials are sent to Claw or the Python worker.
3. Enable Microsoft sign-in on the API with a specific Entra tenant. Configure
   `ConnectionStrings__MarketEdge`, `Portfolios__Enabled` and
   `Portfolios__AllowYahooFills` consistently in the API and worker using secure
   App Service settings. Yahoo must be enabled for US prices and optional India
   fallback. Grant only required SQL read/write and market context permissions,
   not DDL. Keep the worker disabled until the API and database are ready.
   The `dr` API and portfolio worker use separate system-assigned identities
   with `Authentication=Active Directory Managed Identity` and share the
   `portfolio-keys` Azure Files share on `marketedgedrkeys01` at
   `/mounts/portfolioring`. For Azure SQL, use `CREATE USER ... FROM EXTERNAL
   PROVIDER` or the managed identity's **client ID**, not its object ID, when
   supplying a binary service principal SID. Do not reuse the Python SQL login.
   Publish the nullable `portfolio.WatchlistItems.LastSession` change before
   deploying either host. Keep existing expiry dates. Publish `portfolio.OpeningCandles`
   from the automation DACPAC. Grant SELECT to the API and SELECT, INSERT to
   the worker on that table. Neither host needs the legacy exchange calendar
   table or import procedure. Allow outbound HTTPS to
   `query1.finance.yahoo.com`. The worker verifies the first completed five-minute
   candle of `^NSEI` or `^GSPC` once per market, not per portfolio. It checks
   recent opens on startup without replaying trades. Deploy the worker first
   and verify positive candle prices for both markets before switching the API.
4. Deploy the API normally. `.\deploy\deploy-portfolio-worker.ps1` publishes
   only the portfolio worker (`-BuildOnly` just packages it). The script sets
   Always On and the startup command, then verifies the service identity via
   `GET /`. A new app can be deployed without a SQL connection or mounted keys
   in standby: `Portfolios__Enabled=false`, `/` reports `enabled: false`, and
   `/health` returns **503 disabled** by design. When the schema, API, SQL access
   and shared keys are ready, set `Portfolios__Enabled=true` on the worker.
   Confirm `/health` returns **200** and the SQL heartbeat advances. Deployment
   does not change this flag or copy API credentials.
5. Configure the [shared bot and topics](../docs/telegram-paper-portfolios.md)
   and [portfolio settings](../docs/unattended-paper-schedule.md) explicitly.
   No private legacy bot is copied to the shared library. Verify one paper
   portfolio first. For rollback stop the new worker **before** changing the
   API or re-enabling any older scheduler. Preserve jobs, receipts and outbox
   history to avoid duplicate sends or paid reviews.

### Intraday scalping upgrade

The current API and portfolio notification worker require the scalping schema
even before scalping starts. The automation-only package above is **not**
sufficient. For fresh installs use the full DACPAC. For an existing up-to-date
portfolio installation use the following scoped build (omit the `DSP` override
for local SQL Server):

```powershell
dotnet build .\src\MarketEdge.Database\MarketEdge.Database.sqlproj -c Release `
    -p:NetCoreBuild=true -p:PortfolioSchemaScope=ScalpingOnly `
    -p:DSP=Microsoft.Data.Tools.Schema.Sql.SqlAzureV12DatabaseSchemaProvider `
    -p:IntermediateOutputPath=obj\Release\ScalpingAzure\ `
    -o .\src\MarketEdge.Database\bin\Release\ScalpingAzure
```

Back up SQL and the key ring. Stop the worker before upgrading. Generate a
DeployReport and Script, then use exactly the same options for an approved
publish: `DropObjectsNotInSource=False`, `DropConstraintsNotInSource=False`,
`DropIndexesNotInSource=False`, `AllowTableRecreation=False`,
`IgnoreColumnOrder=True`, `ScriptDatabaseOptions=False`,
`ScriptNewConstraintValidation=True`, `BlockOnPossibleDataLoss=True`,
`IncludeTransactionalScripts=True`. The existing DR table has the allocation
column at the end; never rebuild it just to match column order. **All
three drop settings matter**: the package omits legacy Telegram dependencies.
Expect new `portfolio.Scalp*` tables, their indexes/constraints, and a strategy
check accepting `intraday_options_scalping` but leaving legacy enablement
Swing-only. Some SQL versions normalize existing checks and regenerate them;
compare definitions. Reject dropped foreign keys, missing indexes, table
rebuilds, unrelated changes or data loss. Repeat the comparison after upgrade.

The daily **Stop session** control requires the nullable
`portfolio.ScalpSettings.StopRequestedAt` column and `stopping` / `stopped`
in `CK_ScalpRuns_Status`. Publish the scalping DACPAC before installing
the updated worker and API. The API records the exchange-day request using
existing settings permissions; only the worker settles exits and ends runs.

Keep the existing paper grants and restrict new permissions to these
`portfolio` objects. DR's API identity already has schema `SELECT`.

| Object | API additional permissions | Portfolio worker permissions |
| --- | --- | --- |
| ScalpSettings | INSERT, UPDATE | SELECT, UPDATE |
| ScalpRuns | INSERT, DELETE | SELECT, INSERT, UPDATE |
| ScalpRequests | INSERT | None |
| ScalpTape | DELETE | SELECT, INSERT |
| ScalpReviews | None | SELECT, INSERT, UPDATE |
| ScalpMessages | None | SELECT, INSERT |

For paper-only operation do not grant the worker writes to the live authorization,
intent, order, fill or protection tables. Deploy the portfolio worker first, verify its heartbeat
and discovery queries, then deploy API/UI. Retain the existing
protected key ring. No live order
keys or broker write access. Set `Portfolios__ScalpingEnabled=true` on the
portfolio worker in addition to `Portfolios__Enabled=true`. Enable
`Portfolios__AllowYahooFills` on both hosts if using Yahoo for US portfolios.
See [QQQ minute data](#qqq-minute-data) for Alpaca. Allow outbound
HTTPS for the configured broker history/master, enabled market data sources and Foundry, and WSS to
`direct.sahi.com` or `ws.kite.trade`. Do not log WebSocket query strings.
Protect the SQL recordings like the market feed and verify recording and
model data-use rights before enabling. Check the separate scalping heartbeat
in the workbench, not just `/health`.

#### QQQ minute data

The portfolio worker reads the [Alpaca QQQ bars API](https://docs.alpaca.markets/us/reference/stockbarsingle-1)
over HTTPS at `data.alpaca.markets`. No trading endpoint is used. Verify that
the subscription permits the intended users and use of market data before enabling it.

1. **Portfolio worker only:** configure `APCA_API_KEY_ID` and
   `APCA_API_SECRET_KEY` using secure App Service settings or Key Vault
   references. Use a dedicated data credential. Never put credentials in
   the SPA, source control, logs, or the API host.
2. **Portfolio worker only:** `Portfolios__Scalping__Alpaca__Feed` defaults
   to `iex`. Set it to `sip` only with the required real-time entitlement.
   The worker never substitutes delayed SIP bars for a current minute.
3. **API and portfolio worker:** set `Portfolios__Scalping__Alpaca__Enabled=true`
   to use Alpaca first. Keep `Portfolios__AllowYahooFills=true` on both for
   Yahoo fallback. The latter flag also affects other portfolios. If Alpaca
   is off, existing Yahoo-only operation is unchanged. If neither source is
   permitted, QQQ cannot start.
4. Check the run source and daily timeline. If Alpaca authentication, access,
   rate limits, connectivity or minute validation fail, permitted Yahoo
   fallback validates both sessions separately. If neither succeeds, no
   prices are synthesized. Recorded replay uses the saved observations.

Configure outside an active trading session; App Service setting changes
restart the host. No SQL change or India account is needed for this feed.

#### Session calendars and verification

Verified regular-session calendars cover 2025–2026 for NSE and 2025–2027 for
US. For later NSE dates set `Portfolios__Scalping__NseCalendar__yyyy-MM-dd`
to `regular` or `closed` on both hosts for each verified weekday, including
intervening holidays and warm-up. Unverified sessions do not trade.
Use [Simulation](../docs/unattended-paper-schedule.md#rehearsing-a-trading-day)
before daily opt-in. Verify signs, duplicate suppression, approval latency,
premium coverage, independent account selection, Telegram and end-of-day
settlement over new sessions. For rollback pause entries first, verify no
open exposure, preserve receipts, then stop the worker and restore matching
versions. Do not enable an alternative scheduler or grant live permissions.

#### Provisioning the two paper portfolios

Portfolio creation is development-only. There is no creation button or public
`POST /api/portfolios`. After schema deployment, run
[Provision-ScalpingPortfolios.sql](Provision-ScalpingPortfolios.sql) as a
parameterized SQL batch. Bind `@IndiaSwingId` and `@UsSwingId` as the two
existing active Swing portfolio GUIDs for the same tenant and owner. Use
`@Apply` (bit) = `0` to preview, then `1` to create only missing portfolios.
An empty result means both already exist. Archived or duplicate matches stop
the operation. Do not run this on app startup or on user login.

NIFTY receives a separate opening paper balance equal to the India Swing
starting capital including opening adjustments. It does not transfer funds.
QQQ receives no cash ledger. Neither book inherits any settings, schedules,
credentials, subscriptions or grants. The owner configures them in Settings.

## Prerequisites

- [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) — `az login`
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- [sqlpackage](https://learn.microsoft.com/sql/tools/sqlpackage/sqlpackage-download) — `dotnet tool install -g microsoft.sqlpackage`
- [sqlcmd](https://learn.microsoft.com/sql/tools/sqlcmd/sqlcmd-utility) (only for `-SeedData`)
- Node.js (the API publish builds the React app)
- PowerShell 7+

```powershell
az login
az account set --subscription 5bfc6247-f6ee-4d64-8651-711aac18f8f0
```

---

## Quick Start

### A. Reset the database and deploy everything (clean slate)

Deletes the existing database, recreates an empty one, publishes schema + seed data, then
publishes the API (with UI) and the Worker.

```powershell
# 1. Delete the current database
.\deploy\delete-database.ps1 -Force

# 2. Recreate the empty database resource (sqlpackage needs it to exist)
az sql db create --resource-group market-edge-dr-rg-01 `
    --server market-edge-dr-sql-server-01 --name MarketEdge --service-objective S0

# 3. Publish the dacpac + seed data
.\deploy\deploy-database.ps1 -SeedData

# 4. Publish API + UI and both workers
.\deploy\deploy-apps.ps1
```

### B. Deploy app changes only (no database changes)

```powershell
.\deploy\deploy-apps.ps1
```

### C. Full end-to-end in one command

```powershell
# Database (schema + seed) → app settings → API → both workers
.\deploy\deploy-all.ps1 -SeedData
```

All commands default to the `market-edge-dr-rg-01` resources; see **Scripts** below for
per-script parameters and overrides.

---

## Scripts

### 1. Delete the database — `delete-database.ps1`

Permanently deletes the Azure SQL database (schema + data). Verifies the DB exists and
prompts for confirmation (type the database name); pass `-Force` to skip the prompt.

```powershell
# Delete MarketEdge on the dr server (interactive confirm)
.\deploy\delete-database.ps1

# Non-interactive
.\deploy\delete-database.ps1 -Force

# Different target
.\deploy\delete-database.ps1 `
    -ResourceGroup market-edge-dr-rg-01 `
    -SqlServerName market-edge-dr-sql-server-01 `
    -DatabaseName MarketEdge
```

> Note: the server also has a `market-edge-dr-db-01` database. The app uses `MarketEdge`
> (the default). Pass `-DatabaseName market-edge-dr-db-01` only if you intend to delete that one.

### 2. Publish the dacpac — `deploy-database.ps1`

**Nightly pending-watchlist review.** Use `-UseEntra -NightlyReviewOnly -ReportOnly -ReportPath <fresh.xml>`
to preview only the five review columns on `WatchlistItems` and the new `WatchlistReviewRuns` table.
Inspect the complete SQL beside the report. To publish, use another fresh report path with
`-UseEntra -NightlyReviewOnly -ApprovedScriptHash <printed-sha256>`. The script rejects alerts,
partial or unrelated plans, and SQL that differs from the reviewed hash. A complete upgrade
has seven operations; a post-deployment preview must be a no-op. No seeds, permission changes,
table recreation or unrelated drops are allowed by this scope. Deploy the API/UI next with
`deploy-api.ps1`, then the gateway with `deploy-claw.ps1`. See the
[nightly review runbook](../docs/unattended-paper-schedule.md#nightly-watchlist-review-and-selection).

**Telegram, Swing schedules, and watchlist promotion (2026-11-29).** Use
`-UseEntra -TelegramSwingOnly -ReportOnly -ReportPath <fresh.xml>` for the isolated
preview. The only approved change to an existing object was the unique nonclustered
`portfolio.Portfolios (TenantId, OwnerId, Id)` index required by two owner-scoped FKs.
At 17:35:05 UTC production committed 41 create operations: nine empty feature tables,
five explicit indexes (including that owner index), 12 FKs and 15 checks. All constraints
were trusted. The existing two-row `Portfolios` table used 32 KiB (144 KiB reserved);
there were no duplicate keys. The timed interval covering table locks, validation and commit
was 4.204 seconds, not a measurement of client downtime. Rehearsal exercised rollback
and commit; the post-cutover live scoped report and generated script were exact no-ops.
All 17 original table digests and existing constraint/index metadata matched. No Telegram
credentials, subscriptions, schedules, grants or seed records were introduced.

**Manual India force-preview tickets (2026-11-29, 16:02:51 UTC).** Use
`-UseEntra -PreviewTicketsOnly -ReportOnly -ReportPath <fresh.xml>` for the isolated
read-only comparison. Production created only `portfolio.WatchlistPreviewTestTickets`,
with its PK, unique `(PortfolioId, TargetSession, Slot)` key, trusted composite plan FK,
and three trusted checks. The production second preview returned zero operations/alerts.
The reviewed SQL SHA-256 was `6530B95AC52B188EE3236EE68047ACA9DD9E55EEBB59AE3F9DBE8394CE424A36`.

The one-off `Issue-IndiaPreviewTickets-20261130.sql` operator action is **not** a seed or
general budget override. It requires a caller-owned serializable transaction and the
verified owner, original reservation, exact active India plan and target session. It
issued slots 1 and 2, records issuer/time on each receipt, rejects a partial issuance,
and never resets consumed slots. Local rollback, repeat-issue and spent-slot tests passed.
All 16 original portfolio table digests matched at cutover. No US tickets, new grants,
changes to holdings or original budget rows, model calls, or API deployment.

The subsequent owner authorization is **USD 0.20 per extra ticket (200,000 microUSD),
USD 0.40 incremental total**, only for the two original India receipts and accepted plan.
The original reservation remains **150,000 microUSD**; it is not reset or included in
that incremental amount. The ticket table stores identity/consumption, not price.
The sealed operator check verifies the exact issued IDs and reports authorization, not
spend. Increasing the cap does not issue tickets or authorize scheduled or US previews.

**Watchlist lifecycle release (2026-11-29): verified in production at 14:26 UTC.**
Use `-UseEntra -WatchlistLifecycleOnly -ReportOnly -ReportPath <fresh.xml>` for the isolated
preview. Its primary package contains only `WatchlistItems` and `WatchlistBudgetReservations`.
The first seven-operation plan was rejected. Expressing the confidence bounds and allowed
statuses the way SQL Server stores them produced a clean five-operation plan and a zero
second diff without modifying the trusted values check or active unique index. No SQL was
hand-pruned. `Test-WatchlistLifecyclePlan.ps1` checks both the exact report and complete SQL.

After rehearsing rollback and commit on populated synthetic watchlists, the separate
identity-checked, lock-held production transaction (SQL SHA-256
`BF6860713EE49E96C72A663586873F7817A9922ECD51816642DF73565C87D9CF`) dropped the old
status check, created the empty reservations table with its composite PK, added its portfolio
FK, recreated the status check to allow `invalidated`, and added the `MaxMicroUsd = 150000`
check. All three added constraints were validated and trusted before commit. All 15 original
table digests, both active plans and all three item IDs matched. A fresh live scoped report
and complete script were exact no-ops. No API, permission, seed or business-row changes.

The independent read-only full-model report was **not** a release plan: it reported 47
unrelated check replacements and one missing named `DF_Portfolios_Enabled` default.
At least some drift is syntactic (`IN` vs. the stored equivalent `OR` predicates on
`CK_PortfolioExchangeSessions_Market`); do not infer that every difference is harmless.

Builds the SQL project (auto-selects the Azure SQL provider) and publishes the schema via
`sqlpackage`. Add `-SeedData` to also run `Scripts/SeedData.sql`. Prompts for the SQL password.

```powershell
# Schema only
.\deploy\deploy-database.ps1

# Schema + seed data
.\deploy\deploy-database.ps1 -SeedData
```

For an existing Azure SQL database that needs only the new AI portfolio schema, use the
portfolio-scoped DACPAC. It references the existing schema for compilation but does not publish
catalog or options objects or run seed scripts. Sign in with an authorized Azure CLI account and
allowlist only the deployment workstation IP before running:

```powershell
$report = Join-Path $env:TEMP 'marketedge-portfolio-deploy-report.xml'
.\deploy\deploy-database.ps1 -UseEntra -PortfolioOnly -RequireAdditive -ReportOnly -ReportPath $report
# Review the report before applying the same verified scope
.\deploy\deploy-database.ps1 -UseEntra -PortfolioOnly -RequireAdditive -ReportPath $report
.\deploy\deploy-api.ps1
```

The apply command generates a fresh report and blocks any non-create operation or alert. These
commands leave app settings and the worker unchanged. Azure SQL may normalize `IN` and `BETWEEN`
when storing check constraint definitions, so a later report can propose dropping and recreating
equivalent checks. Verify those constraints are present, enabled, and trusted in
`sys.check_constraints`; do not bypass the create-only guard or republish just to reconcile text.

For an update to the Swing context data projection only:

```powershell
$report = Join-Path $env:TEMP 'marketedge-swing-context-report.xml'
.\deploy\deploy-database.ps1 -UseEntra -SwingContextOnly -ReportOnly -ReportPath $report
.\deploy\deploy-database.ps1 -UseEntra -SwingContextOnly -ReportPath $report
```

This mode permits only an `Alter` of the `dbo.SwingPortfolioContextStage2` source view, an `Alter`
of `dbo.SwingPortfolioContextCapture`, and a `Create` or `Alter` of `dbo.SwingPortfolioContextAvailable`.
It does not run seed scripts, change other database objects, or deploy the API. Publish the data projection before
deploying the API that calls them.

#### Existing Swing portfolios → generic paper positions and Swing replay receipts

For the **subsequent entry-thesis and weekly evidence upgrade** on an existing portfolio
deployment, use its separate preview-only scope:

```powershell
$report = Join-Path (New-Item -ItemType Directory -Force .\artifacts\positions-previews).FullName ("theses-" + [guid]::NewGuid() + ".xml")
.\deploy\deploy-database.ps1 -UseEntra -SwingThesesOnly -ReportOnly -ReportPath $report
```

`Test-SwingThesesPlan.ps1` verifies both the exact report items and the complete generated
SQL (including constraint validation and both module bodies). It accepts the entire ten-item
legacy upgrade or the exact no-op. On November 29, 2026 at 08:46:22 UTC, production created the
empty `portfolio.SwingEntryTheses` table (PK, filtered unique fill index, four FKs and two
checks) and altered only `dbo.SwingPortfolioContextStage2` and `dbo.SwingPortfolioContextCapture`.
`Quadrant`, `ADClassification` and `ADRatio` are available in weekly planning evidence; the
certified v1 digest keeps its original projection. All 14 post-retirement portfolio table
digests matched and the next live report had zero operations and alerts.

Use **`-PaperPositionsOnly`**, not a full publish or the create-only `-PortfolioOnly`.
This mode **only previews**. From the repository root with an already authorized Azure login
and network path, run:

```powershell
$out = New-Item -ItemType Directory -Force .\artifacts\positions-previews
$report = Join-Path $out.FullName ("MarketEdge-" + [guid]::NewGuid().ToString('N') + ".xml")
.\deploy\deploy-database.ps1 -SqlServer market-edge-dr-sql-server-01.database.windows.net `
    -DatabaseName MarketEdge -UseEntra -PaperPositionsOnly -ReportOnly -ReportPath $report
```

Inspect the XML **and its sibling `.sql`**. Both must pass the guard. It accepts the complete
reviewed legacy upgrade or an exact no-op, never a partial rollout. No seed/pre/post scripts,
app settings, role memberships, SQL permissions or grant-row updates. Only `PaperPositions.sql`
and `Ticks.sql` are in the primary package. Other portfolio objects are compile-time references; even the
unrelated `Portfolios.Enabled` default is outside this rollout.

| Table (`portfolio`) | Intended changes |
|---|---|
| `Grants` | Four `NOT NULL BIT` permissions for read/open/close/update, all default `0`. Existing plan/execute grants keep their values. |
| `Positions` | Widen ticker from 30 to 80 and realized P&L from `decimal(19,6)` to `(28,6)`; add `swing`/`stock`/`long`/`1` defaults. Replace the position values check and open-ticker index (unique for open Swing rows). |
| `Fills` | Nullable request hash (old fills stay NULL) and unique filtered request index. SQL admits price zero only with `Source='simulated'` and a non-NULL hash; the API additionally requires the direct close operation on an option position. The SQL check alone cannot verify the parent position's instrument. |
| `CashLedger` | Widen amount from `decimal(19,6)` to `(28,6)`; revise amount check for a zero settlement on a simulated close. |
| `PositionMarks` | New, empty receipt table keyed by portfolio and request ID, with nonnegative price and a foreign key to the position in the same portfolio. An option update may record a zero mark; that update is not a fill or a cash-ledger event. No legacy marks are manufactured. |
| `Ticks` | Add nullable `WindowStart` and `ResultJson`, a unique filtered `(PortfolioId, Session, WindowStart)` index for non-NULL windows, and a check for NULL or valid JSON. Preserve historical slot rows and the scheduled-slot index. |

Expected report: **4 Drop** (three named checks and one filtered index), **5 Alter Table**,
**10 Create** (three replacement checks, three indexes, the marks table with PK, its FK and its price check, and the tick JSON check), zero alerts. No table or column drops.
`AllowTableRecreation=False` and data-loss blocking remain on. Table names alone can't prove
the operation is safe: `Test-PaperPositionsPlan.ps1` also compares the complete generated
SQL with `paper-positions-plan.sql.txt`, including all six `WITH CHECK CHECK` statements.
Use standalone `DeployReport` and `Script` actions; on Azure, SqlPackage 170.4.83.3's combined
report/script output omitted the final trust checks. If either check fails, **stop**; do not
publish the full DACPAC, execute a partial script, or regenerate the allowlist automatically.

**Local rehearsal.** Use a trusted archived *pre-feature* DACPAC containing the complete
portfolio schema, `sqlcmd`, `sqlpackage` and a localhost SQL Server with Windows authentication.
The directory passed for evidence must be new. For example, with the archived package from
the November 28 rehearsal baseline:

```powershell
.\deploy\tests\Test-PaperPositionsUpgrade.ps1 `
    -LegacyDacpac .\artifacts\positions-upgrade\legacy.dacpac `
    -EvidenceDirectory (Join-Path '.\artifacts' ('positions-rehearsal-' + [guid]::NewGuid().ToString('N')))
```

The harness creates a unique disposable database, inserts fixed representative data (no
production data), hashes every original column of every portfolio table plus an unrelated
canary, and executes the checked script in one local transaction. It verifies the hashes,
linked plan/watch item, open/closed position and fill history, denied new grants, trusted
constraints and an empty second preview. It drops only the database it created in `finally`.

Rehearsed November 29, 2026 with SqlPackage `170.4.83.3` against the mark- and replay-enabled
package, including populated morning and afternoon legacy tick slots: all 14 original table digests
matched, and the second local report had no operations or alerts. The authorized **read-only**
Azure `MarketEdge` report was byte-identical to the local pre-upgrade report (SHA-256
`EAF0C21E6A441425B15167008308F1A81540DD05EC357CADE2310802A00E4012`). The corresponding
production `.sql` passed the same complete-script check. The separately authorized production
release committed at **2026-11-29 06:32:58 UTC** after verification and cleanup of a same-server
PITR copy. All 13 original portfolio table projections matched under transaction-held locks;
the post-commit live preview contained zero operations and zero alerts. No grant values changed.

**Production boundary:** previewing is not approval to apply. Index replacement, decimal
widening and validating checks may scan/lock populated tables. Re-preview the frozen release
against the live target before any separately authorized maintenance window. Confirm a tested
restore/PITR path, control concurrent writes, and require atomic application and post-checks;
do not grant position rights, deploy the API against a legacy schema, or attempt a destructive
down-migration as part of this preview.

Typical "fresh database" flow:

```powershell
.\deploy\delete-database.ps1 -Force
.\deploy\deploy-database.ps1 -SeedData
```

> The Azure SQL **database resource** must exist for `sqlpackage` to publish into it. If you
> deleted it, recreate the empty DB first (see *Infrastructure setup*) before publishing.

### 3. Publish API + UI and both workers — `deploy-apps.ps1`

Publishes application code only (no database). The API publish builds the React frontend and
bundles it into `wwwroot`. The Python worker and .NET portfolio worker are deployed
independently. Claw is not part of this flow. Use `-PortfolioWorkerAppName` to
override the portfolio Web App and `-SkipPortfolioWorker` to omit it.

```powershell
# Publish API (with UI), Python worker and portfolio worker
.\deploy\deploy-apps.ps1

# Only the portfolio worker / only the Python worker / only the API
.\deploy\deploy-apps.ps1 -SkipApi -SkipWorker
.\deploy\deploy-apps.ps1 -SkipApi -SkipPortfolioWorker
.\deploy\deploy-apps.ps1 -SkipWorker -SkipPortfolioWorker

# First-time deploy: also (re)apply app settings, then publish
.\deploy\deploy-apps.ps1 -Configure -SqlUser sqladmin
```

API and Python worker connection settings are **not** changed unless you pass `-Configure`.
Configure the [portfolio worker](#paper-portfolio-worker) separately.
This preserves existing Azure AI Foundry endpoint, model, key and broker settings.
For an existing environment with schema changes, publish the dacpac first and
then run `deploy-apps.ps1` without `-Configure`. `deploy-all.ps1` reapplies the
base settings but preserves an existing managed-identity API SQL connection.
Change that connection explicitly if moving the API to another SQL server.

The database script explicitly selects the SQL SDK's .NET Core build path and
`netstandard2.1` target, including on Windows. App packages use unique temporary
paths so simultaneous deployments do not overwrite each other's staging files.
API publishing uses existing frontend dependencies, or `npm ci` if they are
absent, and still rebuilds the React production assets.

Before upgrading a database that contains Index Options, follow the
[manual broker and quarterly stock history cutover](../docs/broker-login.md).
Do not enable automatic table drops. Broker credentials are configured by each
signed-in user, not by the worker.

---

## Other scripts

| Script | Purpose |
|--------|---------|
| `deploy-api.ps1` | Build + publish only the .NET API (incl. React UI). |
| `deploy-worker.ps1` | Package + publish only the Python worker. |
| `deploy-portfolio-worker.ps1` | Package and publish only the .NET portfolio worker, then check startup. |
| `deploy-claw.ps1` | Build the replica-local Claw gateway image, push to ACR, roll `market-edge-claw-01` to the digest. Only the image changes; re-pair the owner dashboard afterwards. |
| `configure-apps.ps1` | Set connection strings + app settings for API and Worker. |
| `deploy-all.ps1` | End-to-end: database → settings → API → both workers (use `-Skip*` flags). |

```powershell
# Everything in one shot (prompts for SQL password)
.\deploy\deploy-all.ps1 -SeedData
```

---

## App settings reference

### API (.NET)

| Setting | Description |
|---------|-------------|
| `ConnectionStrings:MarketEdge` | SQL connection string (set as SQLAzure connection string) |
| `AzureStorage__ConnectionString` | Azure Storage connection string |
| `AzureStorage__QueueName` | Queue name (`stage-analysis-jobs`) |

### Worker (Python)

| Setting | Description | Default |
|---------|-------------|---------|
| `SQL_CONNECTION_STRING` | ODBC connection string for SQL Server | — |
| `AZURE_STORAGE_CONNECTION_STRING` | Azure Storage connection string | — |
| `QUEUE_NAME` | Queue name | `stage-analysis-jobs` |
| `YFINANCE_BATCH_SIZE` | Symbols per yfinance batch download | `50` |
| `YFINANCE_BATCH_DELAY` | Seconds between batches | `4.0` |
| `YFINANCE_MAX_RETRIES` | Max retries per batch | `3` |
| `AZURE_LOG_LEVEL` | Azure SDK log level | `ERROR` |

---

## Infrastructure setup (one-time)

If creating resources from scratch (or recreating an empty DB after delete):

```powershell
$RG = "market-edge-dr-rg-01"
$LOCATION = "centralus"

# Resource Group
az group create --name $RG --location $LOCATION

# SQL Server (replace <password>)
az sql server create --resource-group $RG --name market-edge-dr-sql-server-01 `
    --admin-user sqladmin --admin-password <password> --location $LOCATION

# Public access + firewall (allow Azure services)
az sql server update --resource-group $RG --name market-edge-dr-sql-server-01 `
    --enable-public-network true
az sql server firewall-rule create --resource-group $RG `
    --server market-edge-dr-sql-server-01 --name AllowAzureServices `
    --start-ip-address 0.0.0.0 --end-ip-address 0.0.0.0

# SQL Database (empty; dacpac publishes schema into it)
az sql db create --resource-group $RG --server market-edge-dr-sql-server-01 `
    --name MarketEdge --service-objective S0

# Storage Account + Queue
az storage account create --name marketedgedrsa01 --resource-group $RG `
    --location $LOCATION --sku Standard_LRS --kind StorageV2
$CONN = az storage account show-connection-string --name marketedgedrsa01 `
    --resource-group $RG --query connectionString -o tsv
az storage queue create --name stage-analysis-jobs --connection-string $CONN

# App Service Plan (Linux, B1)
az appservice plan create --resource-group $RG --name market-edge-dr-asp-01 `
    --location $LOCATION --sku B1 --is-linux

# API + Worker App Services
az webapp create --resource-group $RG --plan market-edge-dr-asp-01 `
    --name market-edge-dr-api-01 --runtime "DOTNETCORE:8.0"
az webapp create --resource-group $RG --plan market-edge-dr-asp-01 `
    --name market-edge-dr-worker-01 --runtime "PYTHON:3.12"

# Only when provisioning a new portfolio worker; reuse the existing plan.
az webapp create --resource-group $RG --plan market-edge-dr-asp-01 `
    --name market-edge-dr-portfolio-worker-01 --runtime "DOTNETCORE:10.0" `
    --https-only true --basic-auth Disabled --startup-file "dotnet MarketEdge.Portfolios.Worker.dll"
az webapp config appsettings set --resource-group $RG --name market-edge-dr-portfolio-worker-01 `
    --settings Portfolios__Enabled=false SCM_DO_BUILD_DURING_DEPLOYMENT=false --output none
```

---

## Troubleshooting

| Issue | Solution |
|-------|----------|
| dacpac fails publishing to Azure SQL | Script auto-detects and uses the `SqlAzureV12` provider |
| "Deny Public Network Access" on SQL | `az sql server update --enable-public-network true` |
| Worker not processing queue messages | Check `AZURE_STORAGE_CONNECTION_STRING` and `QUEUE_NAME` |
| yfinance throttling errors | Increase `YFINANCE_BATCH_DELAY` (default 4s) |
| Wrong subscription | `az account set --subscription 5bfc6247-f6ee-4d64-8651-711aac18f8f0` |
| Tail logs | `az webapp log tail --resource-group market-edge-dr-rg-01 --name <app>` |
