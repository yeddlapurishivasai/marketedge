# India PAPER workers: production handoff for November 30, 2026

**Status: blocked, not running.** The date is the desired start, not permission to skip a check. Only MarketEdge's owner setting and verified exchange sessions authorize opportunities. No local cron, chat approval, backfill, broker order, budget change or SQL write is part of this deployment.

**API access update for the configured Azure Swing books:** the deployment's `Portfolios:AzureSwing` settings identify the tenant, owner, books, planner and executor. Those workloads authenticate to their existing API roles without an additional owner grant PUT or SQL row. Skip the grant-creation instructions below for the exact configured bindings; they describe the earlier grant-based installation. This does not deploy a worker, enable a schedule, or waive the authenticated lane status checks, calendar and data checks, or spending limits.

**Nov 30 Azure follow-up:** the reviewed `marketedge/paper-schedule` image (`sha256:d996a67bfcdc4ff29356b58835a878489287d0e65a2f56ae7ed83bb8d0551660`) is in the private ACR. Both India worker UAMIs are staged with registry-scoped `AcrPull`; neither was given API or Key Vault permissions. Neither India status job or service is installed. SQL still showed the India schedule disabled, delay 60, and no execution-only grant. Resume with the versioned India secret references and lane-scoped access below, the owner grant, then the two binding checks. A paired dashboard or visible Swing skills do not supply these prerequisites. US scheduling remains off.

## What was verified (read-only)

| Production check | India (priority) | US (optional; leave off) |
|---|---|---|
| Active owner's `long_swing` portfolio | `0cc8d4e0-b32f-4008-a30c-49e0920f3e62` | `e415ea48-a5ab-4759-a004-95be7bfe63c8` |
| Owner GET `/api/portfolios/{id}/schedule`; planner GET `.../agent/schedule/planner` | Both 200, disabled, version 0, delay 60 | Same |
| Persisted schedule / attempts | No setting row, no claimed jobs | Same |
| Actual portfolio grants | Dedicated planner, `canPlan` only; executor absent | Same |
| Executor GET with the dedicated credential | **Not tested**: no configured local executor credential | Same |

Owner/SQL/Entra audit: Nov 30 **00:12 IST** (Nov 29 18:42 UTC). Planner recheck at **00:29 IST**: still off on both. The authenticated India planner calendar returned Nov 30 **09:15-15:30 IST**. At the current delay the eligible starts are **09:45, 15:00, 16:30 IST**, each for five minutes. These are not booked jobs. The owner GET had `recent=[]`, `last=null`, `next=null`, `blockers=[]`; disabled status omits grant and calendar checks. After a late handoff, only future opportunities are eligible.

The existing signed-in MarketEdge owner session and the protected current-user `production-planner.credential.xml` worked for their respective GETs. The delegated Azure CLI API token request lacked consent (`AADSTS65001`); no consent or replacement credential was requested. Existing application roles on the production API:

| Lane | Application client ID | Service-principal **object ID** (grant key) | API app role |
|---|---|---|---|
| Planner | `31a501e5-2ddd-4fba-ad6c-6ca63d5587cc` | `a0ea0c0f-4aa3-4644-8876-a09bd2fd8be2` | `Portfolio.Plan` only |
| Executor | `dae427e9-0df0-4733-ae6e-54e9bd5a1d16` | `432a1a10-971b-45eb-80a4-f7988894bc85` | `Portfolio.Execute` only |

The **missing API scope** for India is an execution-only **portfolio grant**, not an Entra app role, planner grant, positions grant or extra spend allowance. No need to change the US grant.

Azure subscription `5bfc6247-f6ee-4d64-8651-711aac18f8f0`, tenant `d526fa6e-1799-4b62-b774-984a64102a2d`, RG `market-edge-dr-rg-01`. The existing Central India environment `market-edge-claw-env-01` is provisioned. Private ACR `marketedgeclawacr01` has admin/anonymous pull off, legacy registry permissions and ARM-audience auth on. Only the gateway image repository was present. Neither market had the two worker UAMIs, manual smoke jobs or worker apps described below. Secret **values** were not inventoried. `market-edge-claw-01`, its identity, storage, ingress and access policy are not worker resources.

## 1. Prepare without enabling

Run from the repo root in PowerShell **7.5+**. Use trusted code and an exclusive operator change window. Read-only inspection needs an existing authorized Azure CLI session; do not switch tenant or obtain consent on failure:

```powershell
$worker = '.\deploy\Set-ClawPaperWorkers.ps1'
$owner = '.\deploy\Set-ClawPaperOwner.ps1'
$id = '0cc8d4e0-b32f-4008-a30c-49e0920f3e62'
& $worker -Market india                         # default Inspect: ARM GET only
& $owner -Market india -Action BrowserSteps    # offline instructions; no token handling
.\deploy\tests\Test-ClawPaperWorkers.ps1
.\deploy\tests\Test-ClawPaperOwner.ps1
```

**Build locally** from the reviewed checkout. Both lanes use the **`executor`** target: it includes the direct Rust executable and Python/yfinance, not ZeroClaw or a shared owner tool server. Its default CMD is `paper-monitor`; **never run the image with no arguments** against production. The worker manifests always replace command and args.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$acr = 'marketedgeclawacr01'
$repo = 'marketedge/paper-schedule'
$candidate = & $worker -Action Build   # local buildx --platform linux/amd64 --target executor; no push
$image = $candidate.Image
$tag = $candidate.Tag
docker image inspect $image --format '{{.Id}} {{.Os}}/{{.Architecture}} {{.Config.User}}'
```

**Stop here without parent GO.** The following push changes the registry. Publish only the operator-reviewed local image under its new, unique tag. Do not copy or retag the gateway image. Verify the pushed digest against the Docker push receipt (not the local config ID):

```powershell
az acr login --name $acr
docker push $image
$digest = az acr repository show -n $acr --image "${repo}:${tag}" --query digest -o tsv
$digest
```

The parent/platform operator must supply, separately, for **India only**:

* Dedicated UAMIs `me-paper-india-planner-mi` and `me-paper-india-executor-mi` in the exact RG. Give each only required pull access on this ACR and secret-read access for its own listed secrets; no cross-lane reads. Do not reuse the gateway pull identity. The UAMIs are for ACA pull/Key Vault resolution only (`identitySettings.lifecycle=None`), **not** planner/executor API callers. No registration, role assignment, identity creation or vault write is performed by either script.
* Version-pinned Key Vault references to credentials intentionally issued for the two existing application IDs. Use separate secret names `paper-india-planner` and `paper-india-executor`. Only the planner gets `paper-india-foundry` and the approved Responses endpoint. Do not use shared chat tools, ARM login tokens, broker credentials, API/Function/App Service app settings, or search for keys in other services. A local DPAPI file is not a cloud secret reference. If inputs or approvals are unavailable, leave the schedule disabled.
* Confirm ARM access to inspect the environment, registry and UAMIs, attach those UAMIs, and manage **only the named worker jobs/apps**. Parent GO must cover expected ACR/compute cost. No mounts, ingress, owner database connection or other environment changes are needed.

Save a **non-secret** reviewed binding outside the repo (example shape below; replace placeholders). `Plan` rejects mixed markets, unknown fields, tags, unversioned URLs, swapped role references and arbitrary commands/env. If approved inputs do not fit, stop rather than broadening the script at the console.

```json
{
  "market": "india",
  "portfolioId": "0cc8d4e0-b32f-4008-a30c-49e0920f3e62",
  "imageDigest": "sha256:<64 lowercase hex from the reviewed remote manifest>",
  "plannerSecretUrl": "https://<vault>.vault.azure.net/secrets/paper-india-planner/<32 lowercase hex>",
  "executorSecretUrl": "https://<vault>.vault.azure.net/secrets/paper-india-executor/<32 lowercase hex>",
  "foundrySecretUrl": "https://<vault>.vault.azure.net/secrets/paper-india-foundry/<32 lowercase hex>",
  "foundryEndpoint": "https://<approved-resource>.openai.azure.com/openai/v1/responses"
}
```

```powershell
$binding = @{Market='india'; ConfigPath=(Resolve-Path .\india-workers.json).Path}
& $worker -Action Plan @binding  # offline; review both --status jobs AND both eventual services
```

## 2. Add only the missing grant, through the owner API

Keep the schedule **off**. Confirm the signed-in portfolio owner (`6d3713e2-24d1-4bca-bc0b-2b1b544383a9`) and the object/client mappings above. The API origin is `https://market-edge-dr-api-01.azurewebsites.net`; audience `46dd4800-5daf-4625-a493-94607daeba42`. Do not grant the CLI consent to sidestep the current limitation.

The owner grant PUT is an **unconditional upsert**. There is no public grant GET or create-if-absent condition. Require a fresh independent read **and an externally enforced exclusive grant/schedule writer window**, including other clients of the same owner. If either is impossible, stop. A 403/404 or disabled `blockers=[]` is not evidence that the row is absent. An authorized read-only operator can check the fixed book in `MarketEdge` with this SELECT; verify the exact planner row and all flags, not merely a count:

```sql
SELECT SYSUTCDATETIME() AS observedUtc, p.Id, p.Revision, p.Market, p.OwnerId,
       g.PrincipalId, g.CanPlan, g.CanExecute, g.CanReadPositions, g.CanOpenPositions,
       g.CanClosePositions, g.CanUpdatePositions
FROM portfolio.Portfolios AS p LEFT JOIN portfolio.Grants AS g ON g.PortfolioId = p.Id
WHERE p.Id = '0cc8d4e0-b32f-4008-a30c-49e0920f3e62'
  AND p.TenantId = 'd526fa6e-1799-4b62-b774-984a64102a2d';
```

For an already exact executor row, do nothing. Stop for a conflicting row, unrecognized principal or identity mismatch. If absent, the **owner**, not a worker/DB admin, can make exactly this request, once, in the exclusive window:

```http
PUT /api/portfolios/0cc8d4e0-b32f-4008-a30c-49e0920f3e62/grants/432a1a10-971b-45eb-80a4-f7988894bc85
Content-Type: application/json

{"canPlan":false,"canExecute":true,"canReadPositions":false,"canOpenPositions":false,"canClosePositions":false,"canUpdatePositions":false}
```

* **Currently usable owner login:** `& $owner -Action BrowserSteps -Market india` prints the exact same-origin steps for the existing authenticated owner client; the SPA has no grant form. Do not export a bearer, replay another service's credentials or paste code into a browser console. If the owner client cannot make that supported request, this remains a blocker.
* **Already-consented delegated CLI, if available:** use `Get-Help $owner -Parameter GrantReviewPath` for the JSON review record (actual time, portfolio revision, matching object/client and rows, less than five minutes old); then `& $owner -Action GrantExecutor -Market india -ConfirmPortfolioId $id -GrantReviewPath .\india-grant-review.json -ExclusiveGrantWindow`. This does not enable the schedule.
* Expect HTTP 204. Re-read the exact flags before releasing the window. An ambiguous response is **not** permission to retry. No SQL edits, position permissions, preview tickets, extra model budget or US change.

## 3. Prove both credentials in the cloud (no claims)

With parent GO for the two `me-paper-india-{planner,executor}-check` **manual** ACA jobs, run:

```powershell
$go = @{ParentGo=$true; ConfirmPortfolioId=$id}
& $worker -Action Smoke @binding @go
# Wait for both submitted executions to finish. Verify is read-only.
& $worker -Action Verify @binding
```

Each execution runs `/usr/local/bin/marketedge-swing-shadow paper-schedule-worker <lane> --status` with only its lane's secret references and **without** the dispatch flag. Status checks the actual app token role/client, authorized portfolio schedule and matching market/portfolio using the planner calendar or executor state. It does not claim, reserve, preview, call Foundry, tick, send a message or approve anything. The cloud preflight also validates the planner provider configuration or the executor interpreter path. A pass **does not** prove the Foundry key is billable or tomorrow's candles will be fresh.

`Verify` reads both jobs and their latest execution templates/status from ARM; both must be successful, unmodified since start, at most 15 minutes old, and match the reviewed digest, args and bindings. It doesn't trust a local "passed" flag or require access to gateway logs. Failed/unknown/stale evidence blocks enablement. A 401/403/404 warrants checking the dedicated app/role/grant; do not substitute another identity.

## 4. Owner opt-in and separate worker activation

Complete these **before enabling**:

1. Owner personally verifies the India PAPER book, signs in to the intended account, checks the selected Zerodha or Sahi session (or explicitly approved fresh fallback) and accepts unattended budgeted watchlist publication and paper fills. Complete any required owner pairing/notification acceptance separately; neither chat settings nor a delivered notification grants worker permission.
2. Verify actual grants/roles and secret ownership for both callers; existing approved `gpt-6-sol` Global Standard deployment/rates, existing per-session allowance, data entitlements/freshness, Yahoo fill policy and verified market sessions. Do not change any policy or pay for a preview to test. No duplicate local workers, scheduled tasks or active cloud workers for this book. Keep other writers out of the handoff. Make the change well **before** a verified window.
3. After the two binding smokes pass and the owner explicitly agrees, refresh the owner's **Unattended Swing schedule** panel. Leave the existing post-close delay unchanged, check **Enable unattended paper runs**, click **Save schedule**, and confirm. With an already-consented delegated CLI instead:

   ```powershell
   $checks = @{OwnerChecksComplete=$true; ControlPlaneChecksComplete=$true}
   & $owner -Action EnableSchedule @binding -ConfirmPortfolioId $id @checks
   ```

   This is a separate `PUT /api/portfolios/{id}/schedule` using the **fresh** version and delay. On 409, unknown outcome, no next verified opportunity or unexpected blockers, stop and inspect. Never retry by changing the version blindly. An existing enabled schedule is not carte blanche: still verify all checks.
4. With the owner setting now on, require a **new** pair of GET-only smokes proving `enabled=true`, `status=ready`, no lane blockers, and the next verified slot in the right lane. Binding-only smokes cannot authorize activation:

   ```powershell
   & $worker -Action Smoke -RequireReady @binding @go
   # Wait for both "ready" probes; do not run --once.
   & $worker -Action Verify -RequireReady @binding
   ```

5. **Financial-action boundary.** Only after final parent GO and personal owner checks, and outside an active window, install the two continuous private ACA apps. This is the first step that allows the production workers to claim a due window.

   ```powershell
   $checks = @{OwnerChecksComplete=$true; ControlPlaneChecksComplete=$true}
   & $worker -Action Activate @binding @go @checks
   ```

   The command requires fresh ready evidence for **both** lanes before creating either app. It checks readback and a healthy active singleton revision in each. No job cron or public listener: one direct `paper-schedule-worker planner` and one `paper-schedule-worker executor`, each on its own identity and 0.25 vCPU / 0.5 GiB instance, polling MarketEdge. Creation of two resources isn't atomic: if only one succeeds, disable the owner setting immediately and inspect. Never patch an unexpected incumbent or use `--once` as a smoke.

**US is separate:** no command above touches it. Repeat only with explicit US authorization, US ID, US-named secrets/UAMIs and US grant evidence, file and checks. Do not apply a loop over both books.

## Observe, stop, recover

Watch the owner's schedule `next`, `last`, `recent`, blockers and paper receipts. Do not manufacture a claim to demonstrate health. Enabling after a window started does not catch it up. See the [API scheduling contract and error codes](../docs/unattended-paper-schedule.md).

**Stop new claims first:** owner refreshes, unchecks and saves the same setting, or runs `& $owner -Action DisableSchedule -Market india -ConfirmPortfolioId $id` with a supported delegated login. Verify `enabled=false`. This fences outstanding scheduled API operations, not a rollback of committed fills or admitted model requests.

With parent GO to stop the two workers, use ARM's **stop** operation on their exact IDs (no gateway command). Inspect each response; no automatic restart or retry:

```powershell
$base = 'https://management.azure.com/subscriptions/5bfc6247-f6ee-4d64-8651-711aac18f8f0/resourceGroups/market-edge-dr-rg-01/providers/Microsoft.App/containerApps'
foreach ($name in 'me-paper-india-planner','me-paper-india-executor') {
    az rest --method post --url "$base/$name/stop?api-version=2025-01-01" -o none
    az rest --method get --url "$base/${name}?api-version=2025-01-01" --query properties.runningStatus -o tsv
}
```

The installer creates missing resources and refuses drift; it does not rotate secrets, delete or replace revisions. For a restart, keep both apps stopped through a new binding smoke, owner checks/enable and ready smoke. With explicit parent GO, `Activate` repeats the same checks and starts only exact, matching stopped apps. For a new digest or secret version, disable, stop, and have the parent review controlled replacement of only the named workers and obsolete check jobs. Never delete schedule history, reassign a claim, replay a missed slot, or compensate for uncertain cost automatically.
