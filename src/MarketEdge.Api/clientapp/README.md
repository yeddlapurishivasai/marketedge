# React + TypeScript + Vite

## Telegram and unattended Swing runs

Open a Long Swing portfolio's **Settings** tab. Telegram starts disabled:
configure the shared bot in the masked token field, link your account in a
private bot chat, and verify that portfolio's forum topic. Use distinct India
and US topics. Other group members may be able to read topic posts. A queued
test is not a delivery confirmation. **Check test status** reuses the same
request without sending a second message; the last successful delivery can be
from any notification, not just the test.

The unattended schedule is a separate opt-in. It requires a running Claw host,
the appropriate grants, and verified market data. Settings shows the next
verified window, the latest missed opportunity (if applicable), and up to 20
claimed attempts, including while the schedule is disabled. A window is not a
promise of execution; check the listed blockers. Watchlist previews are
unpublished; the active watchlist and Activity reflect committed publication
and additions, not chat output.

Run the frontend mocks with `node --test tests\portfolioOperations.test.mjs`.

## Claw Portfolios

Choose **India** or **United States** on the home page, then open **Claw Portfolios**
from that market's menu (`/india/portfolios` or `/us/portfolios`). Lists and new
portfolios are scoped to the selected market. These simulations use
INR for India and USD for the US. Claw controls when scheduled watchlists run.
For an on-demand run, ask the bound Claw agent to run its watchlist skill. The Watchlist tab shows the accepted plan and its publication time; opening or refreshing it does not start planning.
A watchlist run does not open positions. A granted Long Swing executor can open simulated positions at a scheduled tick when the execution checks pass.

The portfolio name in the header is the switcher; **New portfolio** stays beside it.
Choose a strategy when creating a portfolio. Long Swing has a built-in watchlist planner; the other strategy names do not install new agents or grant tools.
The balance strip shows capital, equity, P&L and available cash. Open position rows
show the current stop and how far it is above or below the last marked price. P&L
is shown in currency and as a percentage of entry price × quantity (before fees for
open positions; recorded realized P&L for closed positions). A stop is a monitored
exit threshold, not a guaranteed fill price. **Risk** is the estimated loss of
entry capital if the trade exits at its current stop: entry cost (including the
paid fee) minus net stop proceeds after the estimated exit fee, floored at zero.
Moving the stop to entry leaves fees at risk. **Total open risk** sums these
amounts across open Swing positions, including pending closes; it excludes
closed/voided trades and unfilled watchlist setups. Gaps can cause a larger loss.
Expand a row to compare original and current risk, inspect the mark source or
setup notes, and access actions.
Expand a Swing setup to see its entry thesis and why it outranks the alternative. A named replacement is conditional, not a pending sale. Expand a filled Swing position to read the thesis at its original entry; legacy fills without a recorded thesis remain visible.
The Watchlist tab shows nightly review badges, reasons, review session/time and
effective priority (`reviewPriority ?? rank`), retaining the server's ordering
within each section. Original accepted rank, entry thesis, rationale, entry band,
stop and session dates remain available. Missing review fields mean **Not yet
reviewed**, with priority falling back to the original rank. **Retained after
review** is not a buy-now signal: fresh-candle and execution checks still apply.
**Waiting for retest** is separate from entry candidates and is not executable
now; a future fresh candle must return to the original trigger–max entry band.
Suspended and review-unavailable setups remain lifecycle-active but appear under
**Entry blocked**. Retired (`omitted`) and other inactive setups stay in
**Watchlist history** for audit. Opening this view never initiates a review.
**Positions** includes close requests, **Watchlist** lists next-session
setups, and **Activity** includes the capital ledger. **Request close** queues a
simulated close; **Void** reverses an open entry and cancels any pending close.
For agent-managed positions, the table shows instrument type, long/short direction, and contract multiplier rather than assuming every quantity is a share count. A price update changes the displayed mark, valuation and unrealized P&L without changing the original fill or cash. Agent collateral is separate from Swing stop risk. **Record simulated close** takes an explicit price and observation time to close an agent-managed position; it never sends a broker order.
With no open positions, the pencil icon next to **Initial capital** opens a popup
to record a ledger adjustment. While a position is open, initial capital is locked
and the **Deposit / Withdraw** icon next to **Total contributed** opens a popup to choose the action and confirm
the amount. Neither action rewrites trading P&L or existing positions.
Close or void open positions before archiving; archived detail links remain
read-only.

Run the focused checks with `node --test tests\portfolios.test.mjs`.

## Stage 2 stock filters

On the Stage 2 page for either market, All Stocks and F&O Stocks include separate
Quadrant (Leading, Weakening, Lagging, Improving) and A/D Class (Accumulating,
Neutral, Distributing) dropdowns. Both default to All and combine using AND with
each other and the existing classification, squeeze, and minimum market-cap
filters. A/D Class describes volume accumulation/distribution, not the Stage 2
classification or relative-strength/momentum Quadrant.

These two filters apply immediately to the loaded stock list without another API
request. Sorting and the displayed count reflect the filtered rows; an empty
match displays an explicit message. Missing values are included under All but
do not match a specific value. Selections are shared between the two stock tabs
for the current page visit, but are not saved across reloads. Top 25, overview,
sector summaries/drill-down, and rotation are unchanged.

Run the focused regression checks with:

```powershell
node --test tests\analysisFilters.test.mjs
```

## India index options workspace

Open `/india/options` from the Indian Market menu. Application authentication is
shared with the rest of the SPA; Connect / Re-login opens the official Zerodha
login flow, and no broker credential is stored in the browser.

Choose NIFTY50/SENSEX and Daily, Weekly, Monthly or Expiry Intraday, then explicitly
Get Forecast. Daily targets roll to the next trading session at 14:00 IST; the
accepted target and snapshot cutoff are recorded on each immutable version.
The page polls persisted detail/job progress only while analysis or the final AI
selection is pending. Tab changes and reading history do not create forecast/AI
requests. Historical predictions remain readable without a live broker session.

Analysis, constituent evidence and all candidate legs/risk rules are kept separate
from the final AI candidate-ID selections. Selling only displays bounded-risk
hedged structures. History shows original predictions and versioned actuals plus
independent **hypothetical** strategy outcomes, not executed trades or portfolio
returns. Missing data, unavailable valuations and uncertain outcomes stay explicit.

History has a per-version Delete action with an explicit irreversible confirmation.
Known active forecasts, AI selections and jobs cannot be deleted. Deleting the
selected version opens the latest remaining saved version, or clears the view
when history is empty; it never generates a replacement forecast or AI call.
Stale deleted versions are removed on refresh. Permission and active-work
conflicts remain visible instead of silently retrying deletion. Shared broker
capture batches are retained by the server, not deleted with a history version.

Routine exchange calendars and spot-session hours are refreshed automatically
from public exchange sources; actual option expiries come from Zerodha. NIFTY50
weights use an explicitly dated, equity-normalized Nippon NiftyBeES holdings
proxy, not official/live index weights. Its provenance is visible in Analysis
and Constituents. The normal workspace has no metadata import, JSON editor or
administrator override section; the backend administration API remains available.

Analysis shows individual market observations grouped by category, not just
aggregate scores. Bullish/bearish labels require supplied directional evidence;
volatility, ADX, OI/PCR, basis, flows and liquidity are non-directional context.
Relative fills use finite stated scales. V5 signed influence fills use the supplied
coverage-adjusted directional weighted fraction on a fixed −1 to +1 scale, not
index points or probabilities. Context indicators have no directional fill.
Legacy snapshots retain explicitly raw, unnormalised vote/context labels; the
browser never reconstructs weights. Fundamental influences stay in Constituents.
Missing observation
timestamps are explicitly labelled as snapshot captures, not observed times.
Epoch sentinels, empty values and invalid timestamps display as **Unavailable**;
saved source payloads are not rewritten or assigned replacement observation times.

Information buttons open keyboard/touch-accessible, dismissible explanations.
Critical execution, quote age, gross/net and risk information stays visible.
Selected Selling watchlist cards expose hedged reference legs, expiry, target,
time exit and index-level breach exits. These are manual monitoring rules, not
orders, automatic stops or guaranteed fills. Missing stop levels remain unavailable.

Rates, dividend yield and fixed trading-cost estimates are optional. Unsupported
IV/Greeks/probabilities remain unavailable. Missing fees produce clearly labelled
gross payoffs, never zero-cost net profit. Quote freshness and market-session
entry restrictions still apply.

Frontend checks (no additional test packages required):

```powershell
npm run build
npx --no-install eslint src\optionsApi.ts src\pages\OptionsPage.tsx
node --test tests\optionsApi.test.mjs tests\optionsDisplay.test.mjs
```

This template provides a minimal setup to get React working in Vite with HMR and some ESLint rules.

Currently, two official plugins are available:

- [@vitejs/plugin-react](https://github.com/vitejs/vite-plugin-react/blob/main/packages/plugin-react) uses [Oxc](https://oxc.rs)
- [@vitejs/plugin-react-swc](https://github.com/vitejs/vite-plugin-react/blob/main/packages/plugin-react-swc) uses [SWC](https://swc.rs/)

## React Compiler

The React Compiler is not enabled on this template because of its impact on dev & build performances. To add it, see [this documentation](https://react.dev/learn/react-compiler/installation).

## Expanding the ESLint configuration

If you are developing a production application, we recommend updating the configuration to enable type-aware lint rules:

```js
export default defineConfig([
  globalIgnores(['dist']),
  {
    files: ['**/*.{ts,tsx}'],
    extends: [
      // Other configs...

      // Remove tseslint.configs.recommended and replace with this
      tseslint.configs.recommendedTypeChecked,
      // Alternatively, use this for stricter rules
      tseslint.configs.strictTypeChecked,
      // Optionally, add this for stylistic rules
      tseslint.configs.stylisticTypeChecked,

      // Other configs...
    ],
    languageOptions: {
      parserOptions: {
        project: ['./tsconfig.node.json', './tsconfig.app.json'],
        tsconfigRootDir: import.meta.dirname,
      },
      // other options...
    },
  },
])
```

You can also install [eslint-plugin-react-x](https://github.com/Rel1cx/eslint-react/tree/main/packages/plugins/eslint-plugin-react-x) and [eslint-plugin-react-dom](https://github.com/Rel1cx/eslint-react/tree/main/packages/plugins/eslint-plugin-react-dom) for React-specific lint rules:

```js
// eslint.config.js
import reactX from 'eslint-plugin-react-x'
import reactDom from 'eslint-plugin-react-dom'

export default defineConfig([
  globalIgnores(['dist']),
  {
    files: ['**/*.{ts,tsx}'],
    extends: [
      // Other configs...
      // Enable lint rules for React
      reactX.configs['recommended-typescript'],
      // Enable lint rules for React DOM
      reactDom.configs.recommended,
    ],
    languageOptions: {
      parserOptions: {
        project: ['./tsconfig.node.json', './tsconfig.app.json'],
        tsconfigRootDir: import.meta.dirname,
      },
      // other options...
    },
  },
])
```
