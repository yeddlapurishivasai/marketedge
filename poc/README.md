# OpenClaw + TheWrap (local only)

Start Docker Desktop in Linux container mode. From the repository root, run:

```powershell
pwsh -NoProfile -File .\poc\Start.ps1
```

Use PowerShell 7.4+ and a recent Docker Compose (tested with 5.0.2). The script
reads the `gpt-6-sol` deployment and Responses endpoint from MarketEdge's
[appsettings.json](../src/MarketEdge.Api/appsettings.json). The API, SQL Server
and an Azure deployment of OpenClaw are not required.

Supply two values at the masked prompts, or set these process environment
variables before starting:

- `MARKETEDGE_FOUNDRY_API_KEY`: the key for that Azure Foundry resource.
- `OPENCLAW_GATEWAY_TOKEN`: a **different**, private random token. Generate and
  save at least 32 characters without spaces in a password manager. Reuse this
  token when restarting.

Docker mounts the two values as secrets. Do not put either in Git or Chat.
Anyone with gateway access can use your Foundry budget and read your connected
TheWrap account, including notes and watchlists. Keep the port local and protect
the Docker volumes. Prompts and tool results go to Foundry; tool arguments go
to TheWrap.

## Connect and verify

The script opens the [launcher](index.html) once the gateway is healthy.
Use the same browser and `127.0.0.1` throughout.

1. [Log in to OpenClaw](http://127.0.0.1:18789/): enter the **gateway token**
   in **Gateway secret**, not the Foundry key. Choose **Connect**. If asked to
   approve a browser, match the displayed request to your device and run:

   ```powershell
   docker compose -f .\poc\compose.yaml exec gateway node openclaw.mjs devices list
   docker compose -f .\poc\compose.yaml exec gateway node openclaw.mjs devices approve <request-id>
   ```

2. [Connect TheWrap](http://127.0.0.1:18789/settings/mcp): expand **thewrap**
   and choose **Sign in**. The read-only configuration banner is expected.
   Use Google on TheWrap's page and allow read access. Keep Settings open for
   the automatic callback. If the tab was blocked, use **Reopen browser tab**.
   [TheWrap](https://thewrap.in/mcp) requires a paid membership and an available
   connected-app slot. Its server URL is `https://mcp.thewrap.in/mcp`.
3. [Open Chat](http://127.0.0.1:18789/chat) and check the model is `gpt-6-sol`.
   Try **"Use TheWrap to compare Polycab and KEI Industries on valuation.
   Include the data dates."** Check the tool activity and compare the answer
   with the returned data. A saved sign-in alone does not verify a tool call.
   Foundry charges and TheWrap usage limits apply.

For later visits, go straight to Chat. If authorization expires or is revoked,
repeat step 2. To revoke access, disconnect the app on TheWrap's setup page.
For a Foundry authorization error, check the resource key and rerun the script.

## Stop

```powershell
docker compose -f .\poc\compose.yaml down
```

This removes the container but keeps its two named volumes, including chat
history, paired devices and TheWrap sign-in. Run the start command again to resume.
