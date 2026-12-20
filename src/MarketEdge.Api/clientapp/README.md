# React + TypeScript + Vite

## Telegram and unattended Swing runs

Open a Long Swing portfolio's **Settings** tab to choose a shared model, budget
and optional Telegram topics. Daily checks and nightly reviews are independent.
The portfolio worker confirms trading with the first completed five-minute
NIFTY 50 or S&P 500 candle. Watchlist reviews need no future exchange dates.
See [paper schedules](../../../docs/unattended-paper-schedule.md).

Run the frontend mocks with `node --test tests\portfolios.test.mjs tests\portfolioCatalog.test.mjs`.

## Intraday Options Scalping

Open **NIFTY Intraday Options Scalping** in India or **QQQ Intraday Options Scalping** in the US.
India tracks NIFTY 50 points and funded paper option premiums in INR. Choose
a connected read account and whole lots in **Settings**. Experimental US
portfolios use delayed QQQ bars and report points only, without cash or a broker.
Choose a review model, daily USD review cap and start schedule. Telegram topics
are optional. **Daily session** shows the latest observations and controls;
pausing entries does not stop exit monitoring. **Activity** includes daily runs.

Use **Simulation** for a completed exchange date. Recorded inputs are preferred.
India history uses your **Use for data** default, not the daily read account.
An optional model override lasts one run. Leave the separate cap blank to block
fresh reviews. Telegram previews are local unless you explicitly opt into real
posts to the displayed daily topics. The ten newest runs open newest first.
Playback and refresh are read-only. If submission is uncertain, inspect the list
and retry only the identical request rather than authorizing another run.

## Paper Portfolios

Choose **India** or **United States** on the home page, then open **Paper Portfolios**
from that market's menu (`/india/portfolios` or `/us/portfolios`). Lists and new
portfolios are scoped to the selected market. Funded portfolios use
INR for India and USD for the US. For Long Swing, use **Run now** or **Save & run now** in Settings after market close.
**Run now** stays visible after completion. Confirm the force rerun prompt
to buy a fresh review for the same close and notify the selected topics on
success. Automatic schedules and duplicate submissions cannot buy another run.
**Nightly run history** in Settings shows active jobs first, their progress
and stop control, plus prior outcomes and Telegram delivery. Selections appear
only on the Watchlist tab.
The Watchlist tab shows the accepted plan and its publication time; opening or refreshing it does not start planning.
A watchlist run does not open positions. A granted Long Swing executor can open simulated positions at a scheduled tick when the execution checks pass.

The market overview shows active portfolios with strategy-specific status,
model and links to each tab. Search by name or model, or filter
for active runs and portfolios needing attention. Open a card or any of its
tabs without leaving the board (`?portfolio=<id>&tab=watchlist`). With multiple
portfolios, the switcher keeps the current tab. **All portfolios** returns to
the filtered cards. Existing links with the ID in the path still work.
**Paper only** means no orders are sent to brokers.
Portfolios and their strategies are provisioned by development, not from the app. Long Swing has a built-in watchlist planner.
The Positions tab shows capital, equity, P&L, risk and available cash. Open position rows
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
setup notes, and access actions. Closed and voided positions are in a collapsed history.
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

## India Broker Login

Open `/india/brokers` from the navbar or India menu. See
[account setup and login](../../../docs/broker-login.md) for authentication,
broker-specific steps and session behavior. Run `node --test tests\brokers.test.mjs`
for the client request and redirect checks.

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
