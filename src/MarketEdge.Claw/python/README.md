# Yahoo candle helper

Install the exact dependencies from `requirements.txt` in a dedicated Python 3.12 virtual environment during setup. Set `MARKETEDGE_CLAW_PYTHON` to that environment's **absolute** interpreter path (`Scripts\python.exe` on Windows). Keep the interpreter and environment writable only by trusted operators. The Rust executable embeds the helper source; it does not load a path or Python code supplied by a model.

The `executor` Docker target includes this environment. The minimal `planner` image does not; a quote-consuming MCP child needs the interpreter in its own runtime, not just on the host.

Connected India Swing requests the finished five-minute NSE candle from MarketEdge first, using the portfolio owner's selected Zerodha or Sahi session. Configure this helper as the backup when that broker is unavailable, including when the owner has not logged in. For `CUPID`, the helper downloads `CUPID.NS` and the adapter accepts only the completed bar ending at the evaluation boundary. Broker credentials are never passed to the helper. The US continues to use this helper as its primary feed.

The helper downloads one ticker's five-minute candles for at most seven days, returns at most 60 completed rows, and uses `Close` without yfinance auto/back adjustment. Yahoo may reflect split adjustments in historical values and offers no real-time, freshness, entitlement or redistribution guarantees. It is labelled separately from broker feeds; executions also require caller-side freshness, session and price-basis validation. The adapter spaces requests and honors provider backoff within each runner instance; it does not cache prices or retry automatically.

Offline tests from this directory: `python -B -m unittest -v`. No broker or Yahoo connection is needed.
