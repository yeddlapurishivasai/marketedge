# Claw on Azure Container Apps (paper pilot)

The gateway in `market-edge-dr-rg-01` (Central India) runs from its private image without an Azure Files mount. The dashboard HTML, JavaScript and CSS come from the same pinned ZeroClaw release as the native binary; startup checks that the gateway actually serves them before it opens the owner proxy. Its Consumption replica is always on (minimum and maximum one, 0.25 vCPU, 0.5 GiB). The old shares are kept for recovery, not used at runtime. The gateway runs native cron only when `MARKETEDGE_NATIVE_CRON=1` on the verified replica-local host; each portfolio's SQL opt-in is still required for native paper jobs. The optional owner-only Telegram inbox is enabled by `MARKETEDGE_OWNER_INBOX=1`.

## Replica-local owner gateway

**Current release:** `MARKETEDGE_NATIVE_CRON=1` runs the native daemon and each Swing agent's declared cron jobs instead of the earlier embedded dispatcher. `MARKETEDGE_OWNER_INBOX=1` enables the shared owner-only [Telegram skill inbox](telegram-paper-portfolios.md); the bot token stays in the API. Select the market agent and say “run the watchlist” or “force run.” A new explicit run does not require an unused session ticket. On success it saves eligible picks and sends the resulting SQL watchlist. Preview-only research remains separate.

### Run a paper workflow once from chat

In the paired owner dashboard, select `india_swing` or `us_swing` and send a whole command. **Force run again** (or **Run watchlist now**) updates the watchlist and sends the resulting SQL list to the saved Telegram topic on success, even if nothing was added. **Apply saved proposal `<UUID> <TICKER...>`** saves eligible picks without another screen. An unconfirmed delivery does not undo the update; check the topic rather than rerunning the screen. **Run paper trading now** separately evaluates a completed candle. **Dry run schedule** only reads the calendar. The owner's Send confirms that command; quoted text, questions and model replies cannot dispatch it. Linked owner Telegram commands use the separately authenticated inbox; unlinked or non-owner messages cannot dispatch.

The watchlist command targets the open verified session (using prior completed-session evidence), otherwise the next verified session. It publishes a new paper plan or, for an existing accepted plan, screens for eligible additions under the existing budget and records a promotion receipt. Re-entry rules, cash limits, reservations and funded-preview limits still apply. It never renews an allowance, removes an existing selection to make room, or places a trade.

The paper-trading command asks the API to evaluate one completed five-minute candle. The API chooses the clock, portfolio, prices and sizes; no broker order or generic execution credential is exposed to chat. It uses the existing paper tick transaction, risk checks and per-window receipt. New setups cannot fill on a bar that began before admission. A closed market, blocked regime, missing data or no in-band candidate may mean no fills. This is the manual trigger for the paper workflow, not an artificial scheduled-slot claim or proof that unattended workers are running.

In **Skills**, choose the agent to see its market's baked-in watchlist and entry-check instructions. Ordinary model turns can read status and request an approval-gated preview or Telegram send. The exact owner commands dispatch directly. The gateway holds no generic executor credential. [Unattended paper runs](unattended-paper-schedule.md) use native ZeroClaw cron and the bound MarketEdge paper API.

**Chat without Key Vault.** On `market-edge-claw-01` in Azure Portal, use **Secrets → Add → Container Apps secret**. Save the approved Foundry deployment key as `foundry-api-key`. Never enter the key in chat, a Dockerfile or command arguments. The provider name `custom.telegram` refers to Foundry, not the bot. Adding a secret name alone does not connect it to the process.

The native model only needs `/mnt/claw-gateway-secrets/foundry-api-key` projected from an ACA Secret volume. This enables model chat, **not** portfolio access. Keep the local pilot's `planner-client-secret` off the Azure gateway. Keep the pull identity restricted to infrastructure use (`lifecycle=None`); it must not read portfolios.

**Azure watchlist identity:** attach the dedicated `me-claw-chat-planner-mi` (`lifecycle=Main`) to the gateway. The Rust client requests an app-only MarketEdge token from ACA's identity endpoint using client ID `18e724a5-3c08-466c-ba1e-f41eed1f2316`. It only accepts the dedicated tenant, API audience, principal and `Portfolio.Plan` role. It does not use a client secret or a scheduled worker identity. The endpoint and platform header are transient process inputs, never config-file entries or logs.

For the two configured Azure Swing books, `Portfolios:AzureSwing` binds tenant, owner, market, portfolio and workload IDs. The authenticated gateway can update the watchlist, request the fixed paper evaluation, and claim a due SQL schedule slot. It cannot supply observations, tickers, quantities or a clock to the evaluation or call general executor/position routes. The API gathers marks server-side, applies normal risk and deduplication rules, and records the caller in SQL.

The frozen SMB image (`sha256:f4d70670fd04d2194e4ab3f6ddd83a18b4618020afc69a5a3af8171e086fc1c6`) requires two SMB mounts on ACA. It cannot run unchanged without those mounts. The `aca-gateway-local` Dockerfile target uses that exact base, retains its non-root entrypoint, native binary and owner proxy, and uses the container's own writable layer. It rejects a mount at or below `/zeroclaw-data`. To build the candidate **locally**, without publishing it:

```powershell
docker buildx build --platform linux/amd64 --provenance=false --load --target aca-gateway-local -t marketedge-owner-gateway:local .\src\MarketEdge.Claw
```

- **Legacy data:** the dashboard starts fresh. Original settings, history and workspace files are not imported. Keep the original `zeroclaw-data` and fence shares intact and detached; the drained recovery snapshot is `2026-11-29T19:28:47.0000000Z`. A storage operator can review it privately if an old file is needed. Do not bake native keys, tokens or SQLite files into the image.
- **Deployment:** use the approved **child manifest digest** in the private ACR. Stage privately with one gateway, min/max one replica, the exact pull and chat-planner identity bindings, and the owner/tenant environment. No Azure Files, command overrides or args overrides. Project **only** the Foundry secret into the gateway. Do not run the legacy SMB `App` or `Fence*` stages for this layout. Publish owner access using the access script below, not by opening ingress directly.
- **After container or replica replacement:** issue a new pairing code privately and pair the browser again. Native pairings/bearers, chat and session history, dashboard settings and workspace files on the writable layer do not carry over. Do not keep a sole copy of important work there. Portfolios, positions and paper receipts remain authoritative in MarketEdge SQL; this procedure does not write or restore SQL. Telegram and scheduling are independent and are not needed for sign-in.

## Legacy SMB provisioning and recovery

Run from the repository root in PowerShell 7.4+, with Docker Desktop set to Linux containers and the authorized MarketEdge subscription active. The script checks the actual App Service plan, tags, storage scope and image identity. Do not copy a desktop bot token, pairing database or `.secret_key` into the image.

```powershell
.\deploy\Deploy-ClawContainerApp.ps1 -Stage Inspect
.\deploy\Deploy-ClawContainerApp.ps1 -Stage Platform
$digest = .\deploy\Deploy-ClawContainerApp.ps1 -Stage Image -ImageTag <unique-release-tag>
.\deploy\Deploy-ClawContainerApp.ps1 -Stage App -ImageDigest $digest
```

Use the immutable `sha256:...` returned by `Image`; do not deploy an unverified mutable tag. The new app starts private. A successful ARM deployment by itself does not mean a running gateway: require an active healthy revision and a ready replica. Keep the database single-writer: no scale-out, parallel writers, other applications mounting the data share, or unguarded overlapping-revision updates. Preserve both the data share and the independent writer-fence share.

The existing production app must find its original `.zeroclaw/config.toml` on the remounted data share. A missing directory or file is a failed restore, not permission to generate a replacement. A disposable local installation can still initialize an empty directory.

The pinned native device and session stores use SQLite WAL. The SMB data mount uses `nobrl` only with a **separate server-locked fence** and an exclusive, persistent `.claw-writer-active` directory on the data share. The marker is never stolen or expired. After an abrupt termination, do not delete it merely because a timeout elapsed or the lock became available. Close ingress, stop the app, verify **all** revisions/replicas are drained and no other workload can mount the share, take a recovery copy, and have the storage operator verify the native SQLite data before clearing only the guard. If these conditions cannot be proved, leave it stopped. Clean shutdown releases it after child processes exit; no state reset is part of an ordinary deployment.

## Browser sign-in and native pairing

On the fenced SMB layout, the supervisor adopts native descendants during shutdown. A live detached process, forced kill, or filesystem flush error leaves the persistent claim in place for operator recovery. An exited child awaiting collection does not by itself block a clean restart. Replica-local mode does not acquire or clear a claim on any share.

Use [the access script](../deploy/Set-ClawContainerAppAccess.ps1) after verifying the private image. It configures a dedicated single-tenant Entra application and checks the owner of the actual portfolios; it does not grant trading rights. `Stage` leaves ingress off, and `Publish` enables it only after reading back the exact owner policy. Keep the dedicated client ID reported by the script for subsequent operations.

```powershell
$image = "marketedgeclawacr01.azurecr.io/marketedge/claw-gateway@$digest"
.\deploy\Set-ClawContainerAppAccess.ps1 -Mode Stage -GatewayContainer gateway -ExpectedGatewayImage $image -ParentGo
.\deploy\Set-ClawContainerAppAccess.ps1 -Mode Publish -GatewayContainer gateway -ExpectedGatewayImage $image -ParentGo
```

1. Follow the **owner login URL printed on successful verification** (`/.auth/login/aad?post_login_redirect_uri=/`). A bare gateway URL before sign-in returns HTTP 401 by design.
2. In the **Azure portal → Container Apps → market-edge-claw-01 → Console → gateway**, run `zeroclaw --config-dir /zeroclaw-data/.zeroclaw gateway get-paircode --new --port 42641`. Only the authorized operator should see the short-lived code. Enter it in your authenticated ZeroClaw dashboard, not Telegram or a chat transcript. This pairs the browser; it is **not** the Telegram `/link` step.
   If a pairing POST returns a blank `403`, check Easy Auth's CSRF rejection reason before blaming the code. Dashboard HTML must send `Referrer-Policy: same-origin` so the browser identifies the dashboard on its own POSTs, without sending a referrer to other sites. Reload the document after an update and generate a fresh code. Do not disable CSRF protection or share the code.
3. Keep the Entra cookie and dashboard bearer private. The native gateway listens on `127.0.0.1:42641` behind the owner edge. The saved outbound Telegram topics and scheduler do not require a separate pairing.

## Owner checks after deployment

- **Automations:** the signed-in, natively paired owner can create, edit, delete, pause/resume and run jobs in **Automations**, and change the cron settings shown there. The supervisor enables this narrow write surface only on the verified replica-local native-cron host (`MARKETEDGE_OWNER_AUTOMATIONS=1` on the edge process). Requests must carry the dashboard's same-origin header and native bearer; agent risk profiles still govern commands and tools. General Config writes, code issuance, reload and upgrade remain console-only. `API 403: Console operation required.` on these automation actions means the old edge image is still running or the host is not in native-cron mode; deploy the updated gateway image, then reload and pair again if the replica changed. Do not disable Entra authentication or native pairing.
  Scheduler settings and dashboard-created jobs survive a daemon restart on the same writable layer, not a container or replica replacement. The baked-in paper job declarations are authoritative: native startup resynchronizes them, restoring deleted jobs and their configured schedules. Pausing the scheduler or deleting a declared paper job can stop unattended wakes; review changes before applying them. Catch-up is off by default; enabling it can dispatch overdue native jobs against current market data, never historical fills. Use **Dry run schedule** for a read-only check; **Run** may invoke a paid model or paper action.
- **Telegram:** use the saved [outbound topic](telegram-paper-portfolios.md) in each portfolio's Settings. A plain test there checks delivery without planning or trading. Do not send commands to the topic.
- **Schedule:** each market agent has one watchlist job and one paper job. The paper job wakes every five minutes on weekdays during daytime local hours; the API checks fresh completed candles, handles the verified final candle at close (with a five-minute grace), and returns successful no-ops outside a verified session. US cron uses `America/New_York`; daylight saving is automatic. **Dry run schedule** reads verified SQL claim checkpoints, not edited native cron or the five-minute cadence. Paper **Run** and direct owner gateway/Telegram commands have no scheduled-slot or run-count cap; same-candle replays still cannot duplicate fills. Check native run history and SQL paper receipts for results. A manual command never changes the owner's schedule opt-in.
