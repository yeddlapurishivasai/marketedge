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

# 4. Publish API + UI + Worker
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

For an update to the Swing context procedures only:

```powershell
$report = Join-Path $env:TEMP 'marketedge-swing-context-report.xml'
.\deploy\deploy-database.ps1 -UseEntra -SwingContextOnly -ReportOnly -ReportPath $report
.\deploy\deploy-database.ps1 -UseEntra -SwingContextOnly -ReportPath $report
```

This mode permits only an `Alter` of `dbo.SwingPortfolioContextCapture` and a `Create` or `Alter`
of `dbo.SwingPortfolioContextAvailable`. It does not run seed scripts, change other database
objects, or deploy the API. For the available-data workflow, publish these procedures before
deploying the API that calls them.

#### Existing Swing portfolios → generic paper positions and Swing replay receipts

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

### 3. Publish API + UI + Worker — `deploy-apps.ps1`

Publishes application code only (no database). The API publish builds the React frontend and
bundles it into `wwwroot`, so this single script covers **API + UI + Worker**.

```powershell
# Publish API (with UI) and Worker
.\deploy\deploy-apps.ps1

# Only the worker / only the API
.\deploy\deploy-apps.ps1 -SkipApi
.\deploy\deploy-apps.ps1 -SkipWorker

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
