# India Broker Login

Open **Broker Login** in the top bar or the Indian Market menu. Old `/india/options`
links redirect here. Sign in to MarketEdge with Microsoft first. Real broker setup
requires a delegated `access_as_user` token with tenant and object IDs, even locally.
App-only callers cannot manage accounts. Broker setup does not require Portfolios.

## Accounts

Use **Add Zerodha account** or **Add Sahi account** for each login. Supply an
identifying label and that account's own credentials. A successful login verifies
the broker identity; duplicates and mismatched re-logins are rejected. Editing
requires fresh credentials and disconnects the old session.

- **Zerodha:** create a Kite Connect app for the account, enable historical data
  access, and register the exact redirect URL displayed on the page. Enter its API
  key and secret, save, then connect using the [official login](https://kite.trade/docs/connect/v3/user/).
  Kite sessions expire at 06:00 IST the next day or earlier if invalidated.
- **Sahi:** create a [key](https://docs.sahi.com/api/v1/reference/authentication/)
  supporting `profile.read` and `marketdata.read`. Normal login requests only
  those scopes. Market-data-only keys without profile access cannot verify account identity.
  **Allow Sahi order access for this login** is an explicit opt-in for a
  deployment-approved account. It additionally requires `orders.read`, `orders.write`,
  `positions.read` and `funds.read` on the same key. If already connected for
  data only, disconnect and log in again before starting. This does not start trading.
  Enter the **API key** (`pk_...`, called `key_id` in Sahi's token request)
  and its matching **API secret** (`sahi_sk_...`). Approve **Regular** keys on Sahi's dashboard before
  connecting each day. For **TOTP**, enter the current six-digit code when connecting,
  never the seed. Sahi's returned expiry is the next 06:00 IST boundary, including
  the same morning for a login before 06:00. No automated renewal.

If Sahi returns `403 Forbidden` during login, check that the approved Regular
key matches the displayed API key ending. If it matches, ask Sahi to confirm
that API keys are enabled for your account. A TOTP key does not require manual
approval. A non-JSON or unrecognized 403 does not establish an approval problem.
For a non-JSON response, report the time (IST), status, response type and
`POST https://apis.sahi.com/api/v1/apikeys/token` to
[Sahi API support](https://www.sahi.com/faq/trade-api/how-do-i-contact-sahi-about-the-api).
Sahi documents a scope or key-type mismatch as `400 InvalidRequest`. Do not
send credentials, authenticator codes or tokens to support.

Connected accounts show their expiry and do not need another login. **Re-login**
appears on a previously linked account only after expiry, invalidation or
disconnection. Selecting an already connected read account in portfolio
settings does not require another login.

The first linked Zerodha account is the initial data default. Choose **Use for
data** on any connected account to change it, or to use Sahi alone. Expiry and
disconnect do not switch accounts. Disconnect clears MarketEdge's saved session;
remove also deletes its saved credentials. These actions do not revoke the app key
at the broker. Signing out of MarketEdge does not stop already authorized jobs.

Paper portfolios use the owner’s selected read account, independently of **Use for
data**. The dedicated .NET portfolio worker reads the broker directly. It never
switches accounts and does not rely on a Claw route. Only the exact completed NSE
five-minute candle is eligible.
The response labels the source `zerodha` or `sahi`. Sahi uses its daily
[instrument file](https://docs.sahi.com/api/v1/reference/scrip-master/) and
[historical candles](https://docs.sahi.com/api/v1/reference/market-data/).
Existing Yahoo fallback remains separately labelled and paper fills still require
`Portfolios:AllowYahooFills`. US feeds are unchanged. Data selection does not enable orders.

**Intraday Options Scalping** has different rules. India daily paper trading
requires the portfolio's selected connected read account for spot ticks,
one-minute history and option depth; there is no Yahoo or account fallback.
Historical simulations use only **your own Use for data default** when recorded
inputs are unavailable. A missing, disconnected or changed default requires
setup or re-login. US QQQ has no broker integration.

## Personal Execution (India NIFTY only)

This is real-money trading, disabled by default. A User or Admin may save
multiple accounts and select **one** per engine on its Execution tab. A
selection is not permission. Log in to that broker and explicitly **Start
Live** each trading day. The worker can then submit new engine entries for
your chosen lots without an open browser. No replay, catch-up orders, account
fallback or automatic reauthorization. Other strategies are paper-only.
Live permission is locked to one account for the session. **Stop Live**
blocks new entries for the day, requests cancellation of unfilled entries
and ends new Sahi target conversions. It does not liquidate filled quantities
or withdraw a working protective stop. Check any in-flight exit at the broker.

**Close remaining positions at your broker before market
close.** Paper exits, including paper square-off, do not close live positions.
Check outstanding orders and stops after a manual sale. Acknowledged, triggered
and filled are different states. Confirm fills at the broker, especially on
disconnect or when the tab requests attention. MarketEdge requests an emergency
exit on confirmed protection failure, but cannot guarantee execution or safely
duplicate an order whose acknowledgement was lost.

**Sahi: option-premium SL and TP.** The worker protects the filled quantity
with one `DAY` stop-limit sell. The trigger is the actual average fill less
`StopPercent`; the limit is the trigger less `LimitOffset` in INR. Both round
down to a tick. The target is the average fill plus `SahiTargetPercent`,
rounded up to a tick. These are option prices, not [On Index](https://www.sahi.com/products/updates/sl-tp-on-the-underlying-set-your-stop-loss-and-target-on-the-spot-chart)
levels. An IOC entry may fill fewer lots than requested.

The target is **worker-monitored, not a second broker order**. While daily
permission is active, a fresh option trade and sufficient best bid at or above
the target can cause the worker to [modify](https://docs.sahi.com/api/v1/reference/orders/#put-v1ordersorder_id--modify-order)
that same stop to a limit sell at the target. The stop is not active while
the limit is working. If it is still open on readback, MarketEdge requests
restoration of the stop on that order. The worker and broker connection must
stay available; a brief price touch can be missed. Check alerts and outstanding
sells directly at Sahi, especially on a partial fill, manual exit, connectivity
loss or unconfirmed modification. The DAY stop does not protect an overnight position.

**Zerodha:** take profits manually. The worker uses one
[single-leg premium GTT](https://kite.trade/docs/connect/v3/gtt/) for the filled
option quantity, not a target order. The trigger is the actual average fill
less the deployment percentage; the sell limit is the trigger less the INR
offset. Both round down to the contract tick. See [deployment gates](../deploy/DEPLOYMENT.md#marketedge-access-and-live-execution).

## Server setup

Enable [Microsoft authentication](authentication.md). Set `Brokers__KiteRedirectUrl`
to the public **same-origin** HTTPS URL ending `/api/india/brokers/zerodha/callback`
(HTTP only on loopback). The callback is anonymous but requires a matching short-lived
protected browser cookie and a single-use account version. Exclude callback query
strings, authorization headers and request bodies from access logs and telemetry.

Persist and protect the ASP.NET Core Data Protection key ring at rest. Share the
same ring and application name `MarketEdge.Brokers` across API replicas and the
[portfolio worker](../deploy/DEPLOYMENT.md#paper-portfolio-worker). Keep old
keys available for decryption; losing them requires account setup again. The API
protects credentials and sessions separately by tenant, owner, broker and account.
Only the API and the dedicated portfolio worker need access. Do not put broker keys, session
tokens or TOTP seeds in source control or the Python or Claw environments.

## Existing database cutover (manual)

Fresh installs need only the new DACPAC. For existing installations, use a maintenance
window and a **verified, restorable backup**. No cleanup is run by deployment.

1. Stop old producers, drain or cancel active options jobs, then stop the old API,
   workers, Claw runners and ingestion writers. Keep them stopped through verification.
   Check active `options_analysis` and `options_strangle` jobs **before** publishing:
   the shared active-week unique index is rebuilt without their old exemptions.
2. Back up the database and record counts for stock history, valid owner/account
   mappings and non-options jobs. Review a deployment report before publishing the
   full DACPAC with `DropObjectsNotInSource=False` and `BlockOnPossibleDataLoss=True`.
   Expect new `dbo.BrokerAccounts` and `dbo.IndianStockQuarterlyFundamentals`, not
   automatic table drops. A portfolio-only package is insufficient.
3. Review a private copy of [Retire-IndexOptions.sql](../deploy/Retire-IndexOptions.sql).
   Run **PREVIEW** first. Check the exact server/database, counts, active jobs and
   dependencies. Resolve unexpected objects or owner mappings before proceeding.
4. Set the two expected names and both backup/writer acknowledgements in the copy.
   Run **PRESERVE**. It inserts missing quarterly rows and known tenant/user Zerodha
   IDs, verifies the copied values and rolls back on conflict. It never copies tokens.
   Compare destination stock rows and owner mappings to the original. Unknown or
   shared local identities are not assigned to users.
5. Only after verification, separately choose **CLEANUP** and set the confirmation
   phrase in the script. If any login rows remain unbound, resolve them first or
   explicitly acknowledge their loss. This removes all 25 old tables, the empty
   schema and just the two retired job types, including their history. Confirm the
   old schema is absent and preserved rows and other job counts are unchanged.
6. Deploy the updated API, SPA, Python services and Claw together. Retire the old
   options settings and worker secrets. Owners use **Set up** and sign in again.
   Check an authorized paper candle and a stock fundamentals refresh. To roll back,
   stop writers, restore the backup and redeploy the matching old versions together.
