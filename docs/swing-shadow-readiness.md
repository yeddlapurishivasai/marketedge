# Long Swing shadow readiness diagnostics

The read-only readiness endpoint is disabled by default and unavailable outside the ASP.NET Core `Development` environment. To inspect a **local development database**, set `SwingShadow__EnableDiagnostics=true` in the API process and run the local API as usual. The endpoint inherits existing API authentication settings. Do not expose an unauthenticated development API remotely.

```powershell
Invoke-RestMethod 'http://localhost:5062/api/india/swing-shadow/readiness?session=2026-11-25'
Invoke-RestMethod 'http://localhost:5062/api/us/swing-shadow/readiness?session=2026-11-25'
```

The date is the requested exchange-local session date, not the current UTC date. The result reports the latest completed Stage 2 job for the market (not pinned to the requested session), well-formed daily bar row counts for the date, recorded long-side hits from completed scanner jobs, and a regime snapshot for that exact date if present. A positive hit count is stored evidence, not proof the scan covered the correct universe. A zero count with `coverage: "unknown"` must not be interpreted as a complete no-hit result.

`prerequisitesReady` is always `false` for this legacy evidence probe. It is not a gate for the Claw planner. The planner uses the separate [available session data](./SwingPortfolioContext.md) path. This endpoint does not verify bar finality or per-symbol scanner coverage, enqueue jobs, download prices, talk to a model, change data, or call a broker.

See the [Long Swing shadow runner](../src/MarketEdge.Claw/README.md) for the offline workflow using synthetic or separately prepared snapshots.
