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
  supporting `profile.read` and `marketdata.read`. MarketEdge requests only those
  scopes. Market-data-only keys without profile access cannot verify account identity.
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
`Portfolios:AllowYahooFills`. US feeds are unchanged. There is no live order routing.

**Intraday Options Scalping** has different rules. India daily paper trading
requires the portfolio's selected connected read account for spot ticks,
one-minute history and option depth; there is no Yahoo or account fallback.
Historical simulations use only **your own Use for data default** when recorded
inputs are unavailable. A missing, disconnected or changed default requires
setup or re-login. US QQQ has no broker integration.

The worker contains **disabled** India execution adapters. Neither logging in,
setting a data default, enabling paper, nor running simulations can place
orders. The separate execution design binds each approved account to the
signed-in owner, portfolio, session date, quantity and limits. Each account
has independent exposure, exits and reconciliation. A valid daily approval
would not require keeping a browser open; it cannot roll into a new day.
There is no production order transport or activation switch in this release.

[Sahi's app](https://www.sahi.com/products/updates/sl-tp-on-the-underlying-set-your-stop-loss-and-target-on-the-spot-chart)
supports index-level stops for options. The [public order API](https://docs.sahi.com/api/v1/reference/orders/)
does not establish that mixed index-stop/premium-target contract. Do not send
index levels as an option trigger. [Kite two-leg GTT](https://kite.trade/docs/connect/v3/gtt/)
uses option prices and NRML for index options; a triggered order is not an
executed fill. Live authorization, write scopes, broker protection, premium
distances, emergency/square-off policies and monitored results require separate
verification and approval before any real routing is introduced.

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
