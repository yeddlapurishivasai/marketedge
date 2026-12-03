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
| Worker App Service | `market-edge-dr-worker-01` |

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

# 4. Publish API + UI + Worker + Claw
.\deploy\deploy-apps.ps1
```

### B. Deploy app changes only (no database changes)

```powershell
.\deploy\deploy-apps.ps1
```

### C. Full end-to-end in one command

```powershell
# Database (schema + seed) → app settings → API → Worker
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

### 3. Publish API + UI + Worker + Claw — `deploy-apps.ps1`

Publishes application code only (no database). The API publish builds the React frontend and
bundles it into `wwwroot`, so this single script covers **API + UI + Worker**. It then runs
`deploy-claw.ps1` to build the Claw gateway image (Docker Desktop, Linux containers), push it to
`marketedgeclawacr01` and roll `market-edge-claw-01` to the new digest.

```powershell
# Publish API (with UI), Worker and Claw gateway
.\deploy\deploy-apps.ps1

# Only the worker / only the API / skip the Claw image build
.\deploy\deploy-apps.ps1 -SkipApi -SkipClaw
.\deploy\deploy-apps.ps1 -SkipWorker -SkipClaw
.\deploy\deploy-apps.ps1 -SkipClaw

# Only the Claw gateway (or redeploy/roll back an already-pushed digest)
.\deploy\deploy-claw.ps1
.\deploy\deploy-claw.ps1 -ImageDigest sha256:<64 hex>

# First-time deploy: also (re)apply app settings, then publish
.\deploy\deploy-apps.ps1 -Configure -SqlUser sqladmin
```

App settings/connection strings are **not** changed unless you pass `-Configure`
(only needed on first deploy or when settings change).
This preserves existing Azure AI Foundry endpoint, model, key and broker settings.
For an existing environment with schema changes, publish the dacpac first and
then run `deploy-apps.ps1` without `-Configure`; `deploy-all.ps1` always reapplies
the base connection settings.

The database script explicitly selects the SQL SDK's .NET Core build path and
`netstandard2.1` target, including on Windows. App packages use unique temporary
paths so simultaneous deployments do not overwrite each other's staging files.
API publishing uses existing frontend dependencies, or `npm ci` if they are
absent, and still rebuilds the React production assets.

The strangle worker also requires explicit annualized decimal
`MARKETEDGE_STRANGLE_RISK_FREE_RATE` and `MARKETEDGE_STRANGLE_DIVIDEND_YIELD`.
These are pricing inputs, separate from the already configured AI model.
Missing inputs deliberately leave IV/Greeks/X suggestions unavailable; deployment
does not invent rates or yields. See the [options guide](../src/MarketEdge.Api/Options.md).

---

## Other scripts

| Script | Purpose |
|--------|---------|
| `deploy-api.ps1` | Build + publish only the .NET API (incl. React UI). |
| `deploy-worker.ps1` | Package + publish only the Python worker. |
| `deploy-claw.ps1` | Build the replica-local Claw gateway image, push to ACR, roll `market-edge-claw-01` to the digest. Only the image changes; re-pair the owner dashboard afterwards. |
| `configure-apps.ps1` | Set connection strings + app settings for API and Worker. |
| `deploy-all.ps1` | End-to-end: database → settings → API → Worker (use `-Skip*` flags). |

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
