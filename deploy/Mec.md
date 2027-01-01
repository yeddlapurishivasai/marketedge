# Hosted OpenClaw research

This deployment is separate from the [local POC](../poc/README.md). It uses a
single always-on Azure Container Apps replica in Central India, a Basic private
registry and a dedicated Entra browser login. Hosting and model requests cost
money. No SQL schema, worker, broker or trading permissions are involved.

Use PowerShell 7.4+, Docker Desktop in Linux mode and Azure CLI from the repo
root. The operator must be signed into the expected subscription and able to
manage the dedicated resources, registry pull assignment, Entra login and API
settings. The deployment reads the configured root admin and non-secret Foundry
endpoint and model metadata. Never supply a key on a command line.

## Test and stage

```powershell
.\deploy\tests\Test-Mec.ps1
.\src\MarketEdge.OpenClaw\test.ps1
.\deploy\Deploy-Mec.ps1 -Stage Inspect
.\deploy\Deploy-Mec.ps1 -Stage Stage
```

Inspect is read-only. On the first run, the script selects `mec`, `mec01`,
`mec02`, etc. It reuses the verified deployment on later runs. Keep its
ownership tags. Stage creates the environment, a registry with pull-only
identity, both pinned images, a private proxy-only revision and the dedicated
single-tenant login. The only public target once enabled is the edge proxy
on port 8080. The gateway listens on loopback, and the readiness probe on
8081 is private. No public access is enabled by Stage.

In **Azure Portal > Container Apps > the selected app > Secrets**, add a
Container Apps secret named `foundry-api-key`. Use the key for the existing
Foundry resource that hosts both `gpt-6-sol` and `gpt-6.3-astra`. Do not copy
it into this repo, the browser links, chat or logs. The script checks the
reference, not the value. Local POC consent and tokens are never transferred.

```powershell
.\deploy\Deploy-Mec.ps1 -Stage Configure
.\deploy\Deploy-Mec.ps1 -Stage Probe
```

Configure attaches the gateway using the secret reference and waits for
readiness. Probe is an explicit paid action for an approved deployment: one
short Responses request per model, no retries, no user data. Run it from an
interactive terminal. If either response is missing, unexpected or uncertain,
leave ingress closed. Do not repeat a paid attempt. Only proceed with the
revision printed by a successful Probe.

## Publish

```powershell
.\deploy\Deploy-Mec.ps1 -Stage Publish -VerifiedRevision '<verified revision>'
.\deploy\Deploy-Mec.ps1 -Stage Verify
.\deploy\deploy-apps.ps1 -SkipWorker -SkipPortfolioWorker
.\deploy\Deploy-Mec.ps1 -Stage EnableTab
```

Publish verifies the exact owner policy, HTTPS origin and anonymous denial,
including WebSocket requests. It closes ingress on verification failure.
EnableTab sets only `OpenClaw__PublicOrigin` on the API after verification.
Confirm the current deployed API/SPA, authentication and existing worker
health. Verify the tab is hidden for a second admin and ordinary users.

## Owner checks and recovery

1. In MarketEdge open **OpenClaw > Connect TheWrap**. Sign in with the same
   Microsoft account if prompted. In MCP settings expand **thewrap**, select
   **Sign in**, use Google on TheWrap and allow read access. If blocked, use
   **Reopen browser tab**. The server is `https://mcp.thewrap.in/mcp`; the
   browser returns to the gateway's `/oauth/provider/callback`. This needs a
   paid membership and an available connected-app slot.
2. **Open Chat** starts with Sol; select Astra in the model picker as needed.
   There is no automatic model fallback. Ask a research question and check
   the actual tool activity and dates. Prompts and tool results go to Foundry;
   TheWrap receives tool arguments and can supply private notes and watchlists.
3. Sessions are independent. Sign out of MarketEdge and visit `/.auth/logout`
   on the gateway to end its Entra session. Revoke the app on
   [TheWrap](https://thewrap.in/mcp) to revoke Google-backed access. A new
   replica loses chats, pairing and OAuth state. Reconnect when required.

To roll back or change the owner, run `-Stage DisableTab` and `-Stage Close`
before changing any bindings. Closing ingress alone does not stop billing.
Keep the gateway private until the owner, redirect and model checks pass.
Redeploy the previous known-good API/UI if necessary. To replace gateway
images, use `-Stage Stage -UpdateImages` from the desired reviewed version,
then Configure, separately authorize any new paid checks and repeat the
publish sequence. Do not rotate secrets by rebuilding the image; update the
Azure secret and apply it to a new revision. Never restore retired services.
