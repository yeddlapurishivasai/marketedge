use std::collections::{BTreeMap, BTreeSet};

use chrono::{DateTime, NaiveDate, TimeDelta, Utc};
use chrono_tz::{America::New_York, Asia::Kolkata};
use rust_decimal::{Decimal, prelude::ToPrimitive};
use serde::{Deserialize, Serialize};

pub mod providers;

const CONTRACT: &str = "marketedge.swing-shadow.v1";
const BAR_LIMIT: usize = 60;

#[derive(Clone, Copy, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum Market {
    India,
    Us,
}

#[derive(Clone, Copy, Debug, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Regime {
    RiskOn,
    SelectiveRiskOn,
    Caution,
    RiskOff,
    Mixed,
    Unavailable,
}

impl Regime {
    fn capacity(self) -> usize {
        match self {
            Self::RiskOn | Self::SelectiveRiskOn => 3,
            Self::Caution | Self::Mixed => 1,
            _ => 0,
        }
    }
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Context {
    pub schema_version: String,
    pub snapshot_id: String,
    pub portfolio_id: String,
    pub market: Market,
    pub as_of_session: NaiveDate,
    pub session: Session,
    pub cash: Decimal,
    pub planning_equity: Option<Decimal>,
    pub planning_regime: Regime,
    pub cost_per_share_per_side: Decimal,
    pub prerequisites_ready: bool,
    pub skill_prompt: String,
    pub max_selected: usize,
    pub max_open_swing_positions: usize,
    pub max_prompt_bytes: usize,
    pub positions: Vec<Position>,
    pub current_watchlist: BTreeMap<String, WatchItem>,
    pub closed_position_context: serde_json::Value,
    pub candidates: Vec<Candidate>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Session {
    pub date: NaiveDate,
    pub open: DateTime<Utc>,
    pub close: DateTime<Utc>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct WatchItem {
    pub id: String,
    pub last_allowed_session: NaiveDate,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Position {
    pub id: uuid::Uuid,
    pub opened_at: DateTime<Utc>,
    pub completed_sessions: u32,
    pub last_price: Option<Decimal>,
    pub mark_at: Option<DateTime<Utc>>,
    pub entry_thesis: Option<EntryThesis>,
    pub rotation_review_eligible: bool,
    pub ticker: String,
    pub quantity: u32,
    pub entry: Decimal,
    pub initial_stop: Decimal,
    pub current_stop: Decimal,
    pub completed_sma10: Option<Decimal>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Candidate {
    pub ticker: String,
    pub stage2: bool,
    pub technical_hit: Option<bool>,
    pub fundamental_hit: Option<bool>,
    pub technical: serde_json::Value,
    pub fundamental: serde_json::Value,
    pub stock_ai: serde_json::Value,
    pub scanner_performance: serde_json::Value,
    pub breakout: serde_json::Value,
    pub near_breakout: serde_json::Value,
    pub moving_averages: MovingAverages,
    pub daily_candles: Vec<Candle>,
    pub confirmed_swing_lows: BTreeMap<String, Decimal>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct MovingAverages {
    pub sma10: Option<Decimal>,
    pub sma20: Option<Decimal>,
    pub sma50: Option<Decimal>,
    pub sma200: Option<Decimal>,
    pub ema20: Option<Decimal>,
    pub ema10: Option<Decimal>,
    pub ema10_as_of: Option<NaiveDate>,
    pub ema10_reference_close: Option<Decimal>,
    pub close_vs_ema10_pct: Option<Decimal>,
}

pub type Candle = (NaiveDate, Decimal, Decimal, Decimal, Decimal, u64);

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Selection {
    pub snapshot_id: String,
    pub portfolio_id: String,
    pub target_session: NaiveDate,
    pub watchlist: Vec<Pick>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Pick {
    pub ticker: String,
    #[serde(serialize_with = "rust_decimal::serde::arbitrary_precision::serialize")]
    pub confidence: Decimal,
    pub reason: String,
    pub entry_thesis: EntryThesis,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub replacement: Option<Replacement>,
    #[serde(serialize_with = "rust_decimal::serde::arbitrary_precision::serialize")]
    pub trigger: Decimal,
    #[serde(serialize_with = "rust_decimal::serde::arbitrary_precision::serialize")]
    pub max_entry: Decimal,
    pub stop_evidence_id: String,
    pub max_quantity: u32,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct EntryThesis {
    pub setup: String,
    pub confirmation: String,
    pub invalidation: String,
    pub priority_rationale: String,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Replacement {
    pub position_id: uuid::Uuid,
    pub reason: String,
}

fn bounded_text(value: &str, max: usize) -> bool {
    !value.trim().is_empty() && value.encode_utf16().count() <= max
}

#[derive(Deserialize, Serialize, Clone, Copy, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum Slot {
    Morning,
    Afternoon,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct SlotInput {
    pub slot: Slot,
    pub checked_at: DateTime<Utc>,
    pub regime: Regime,
    pub regime_current_for_session: bool,
    pub max_observation_age_seconds: BTreeMap<String, u32>,
    pub observations: BTreeMap<String, Observation>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Observation {
    pub source: String,
    pub observed_at: DateTime<Utc>,
    pub price: Decimal,
    pub execution_quality: bool,
}

#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case", tag = "decision")]
pub enum Decision {
    Skip {
        reason: &'static str,
    },
    Hold,
    WouldRaiseStop {
        stop: Decimal,
    },
    WouldExit {
        quantity: u32,
        price: Decimal,
        reason: &'static str,
    },
    WouldEnter {
        quantity: u32,
        price: Decimal,
        stop: Decimal,
        planned_loss: Decimal,
    },
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Report {
    pub dry_run: bool,
    pub trading_writes: usize,
    pub scheduled_at: DateTime<Utc>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub plan_error: Option<String>,
    pub decisions: Vec<DecisionRow>,
}

#[derive(Debug, Serialize)]
pub struct DecisionRow {
    pub ticker: String,
    #[serde(flatten)]
    pub outcome: Decision,
}

fn positive(value: Decimal) -> bool {
    value > Decimal::ZERO && value <= Decimal::from(1_000_000_000)
}

pub fn valid_ticker(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 30
        && value
            .bytes()
            .all(|b| b.is_ascii_uppercase() || b.is_ascii_digit() || b".-&".contains(&b))
}

impl Context {
    fn validate_portfolio(&self) -> Result<(), String> {
        let tz = match self.market {
            Market::India => Kolkata,
            Market::Us => New_York,
        };
        if self.schema_version != CONTRACT
            || self.portfolio_id.is_empty()
            || self.snapshot_id.is_empty()
            || self.as_of_session >= self.session.date
            || self.session.open >= self.session.close
            || self.session.open.with_timezone(&tz).date_naive() != self.session.date
            || self.session.close.with_timezone(&tz).date_naive() != self.session.date
            || self.max_open_swing_positions == 0
            || self.cash < Decimal::ZERO
            || self.cash > Decimal::from(1_000_000_000_000u64)
            || self.cost_per_share_per_side < Decimal::ZERO
            || self.cost_per_share_per_side > Decimal::from(1_000_000)
        {
            return Err(
                "invalid snapshot version, portfolio configuration, cash, or session".into(),
            );
        }
        let mut tickers = BTreeSet::new();
        let mut ids = BTreeSet::new();
        for position in &self.positions {
            if !valid_ticker(&position.ticker)
                || position.id.is_nil()
                || !ids.insert(position.id)
                || !tickers.insert(&position.ticker)
                || position.quantity == 0
                || !positive(position.entry)
                || !positive(position.initial_stop)
                || position.initial_stop >= position.entry
                || !positive(position.current_stop)
                || position.current_stop < position.initial_stop
                || position
                    .completed_sma10
                    .is_some_and(|value| !positive(value))
            {
                return Err(format!(
                    "invalid or duplicate open position: {}",
                    position.ticker
                ));
            }
        }
        Ok(())
    }

    fn validate_candidates(&self) -> Result<(), String> {
        if !self.prerequisites_ready {
            return Err("candidate prerequisites are incomplete".into());
        }
        if self.skill_prompt.trim().is_empty()
            || !(1..=100).contains(&self.max_selected)
            || !(1..=2_000_000).contains(&self.max_prompt_bytes)
        {
            return Err("invalid planning configuration".into());
        }
        let mut tickers = BTreeSet::new();
        for row in &self.candidates {
            if !valid_ticker(&row.ticker)
                || !tickers.insert(&row.ticker)
                || row.daily_candles.len() > BAR_LIMIT
                || row
                    .daily_candles
                    .windows(2)
                    .any(|pair| pair[0].0 >= pair[1].0)
                || row
                    .daily_candles
                    .iter()
                    .any(|&(date, open, high, low, close, _)| {
                        date > self.as_of_session
                            || ![open, high, low, close].into_iter().all(positive)
                            || low > open.min(close)
                            || high < open.max(close)
                    })
                || row
                    .confirmed_swing_lows
                    .values()
                    .any(|&value| !positive(value))
                || [
                    row.moving_averages.sma10,
                    row.moving_averages.sma20,
                    row.moving_averages.sma50,
                    row.moving_averages.sma200,
                    row.moving_averages.ema20,
                ]
                .into_iter()
                .flatten()
                .any(|value| !positive(value))
            {
                return Err(format!(
                    "invalid or duplicate candidate row: {}",
                    row.ticker
                ));
            }
        }
        Ok(())
    }

    fn eligible(&self, row: &Candidate) -> bool {
        self.prerequisites_ready
            && row.stage2
            && (row.technical_hit == Some(true) || row.fundamental_hit == Some(true))
            && !self.positions.iter().any(|p| p.ticker == row.ticker)
            && self
                .current_watchlist
                .get(&row.ticker)
                .is_none_or(|item| item.last_allowed_session >= self.session.date)
    }

    fn scheduled_at(&self, slot: Slot) -> Result<DateTime<Utc>, String> {
        self.session.scheduled_at(self.market, slot)
    }
}

impl Session {
    /// Resolve a live or replay monitoring slot against the exchange session supplied by the API.
    pub fn scheduled_at(&self, _market: Market, slot: Slot) -> Result<DateTime<Utc>, String> {
        let at = match slot {
            Slot::Morning => self.open + TimeDelta::minutes(30),
            Slot::Afternoon => self.close - TimeDelta::minutes(30),
        };
        if at <= self.open || at >= self.close {
            return Err("scheduled Swing slot is outside the supplied exchange session".into());
        }
        Ok(at)
    }
}

pub fn prompt(context: &Context) -> Result<String, String> {
    context.validate_portfolio()?;
    context.validate_candidates()?;
    let envelope = serde_json::json!({
        "snapshotId": context.snapshot_id, "portfolioId": context.portfolio_id,
        "market": context.market, "asOfSession": context.as_of_session,
        "targetSession": context.session.date, "maxSelected": context.max_selected,
        "cash": context.cash, "maxOpenSwingPositions": context.max_open_swing_positions,
        "costPerSharePerSide": context.cost_per_share_per_side,
        "planningEquity": context.planning_equity, "planningRegime": context.planning_regime,
        "currentWatchlist": context.current_watchlist, "positions": context.positions,
        "closedPositionContext": context.closed_position_context, "skillPrompt": context.skill_prompt,
        "candleColumns": ["date", "open", "high", "low", "close", "volume"],
        "priceBasis": "raw execution basis; supplied by fixture/exporter",
        "requestedDailyBars": BAR_LIMIT
    });
    let rules = include_str!("../prompts/long-swing-selection.md").trim_end();
    let mut output =
        format!("{rules}\nCONTEXT\n{envelope}\nCANDIDATES (one JSON line per ticker)\n");
    for row in context
        .candidates
        .iter()
        .filter(|row| context.eligible(row))
    {
        let mut payload = serde_json::to_value(row).map_err(|error| error.to_string())?;
        let provisional = row.technical["isIntraday"].as_bool() == Some(true)
            && row
                .daily_candles
                .last()
                .is_some_and(|candle| candle.0 == context.as_of_session);
        payload["latestDailyBarProvisional"] = provisional.into();
        payload["completedDailyBarCount"] =
            (row.daily_candles.len() - usize::from(provisional)).into();
        payload["dailyHistoryIncomplete"] = (row.daily_candles.len() < BAR_LIMIT).into();
        let line = payload.to_string();
        if output.len() + line.len() + 1 > context.max_prompt_bytes {
            return Err("candidate prompt exceeds byte budget; no partial prompt generated".into());
        }
        output.push_str(&line);
        output.push('\n');
    }
    if output.len() > context.max_prompt_bytes {
        return Err("prompt metadata exceeds byte budget".into());
    }
    Ok(output)
}

/// Validate a planning reply without evaluating a slot or checking execution readiness.
pub fn validate_reply(context: &Context, selection: &Selection) -> Result<(), String> {
    context.validate_portfolio()?;
    validate_selection(context, selection).map(|_| ())
}

fn validate_selection<'a>(
    context: &'a Context,
    selected: &'a Selection,
) -> Result<Vec<(&'a Pick, Decimal)>, String> {
    context.validate_candidates()?;
    if context.snapshot_id != selected.snapshot_id
        || context.portfolio_id != selected.portfolio_id
        || context.session.date != selected.target_session
        || selected.watchlist.len() > context.max_selected
    {
        return Err(
            "selection does not match the portfolio, snapshot, target session, or size limit"
                .into(),
        );
    }
    let mut seen = BTreeSet::new();
    selected
        .watchlist
        .iter()
        .enumerate()
        .map(|(index, pick)| {
            let stop = context
                .candidates
                .iter()
                .find(|row| row.ticker == pick.ticker && context.eligible(row))
                .and_then(|row| row.confirmed_swing_lows.get(&pick.stop_evidence_id))
                .copied()
                .ok_or_else(|| {
                    format!(
                        "ineligible ticker or unknown swing-low evidence: {}",
                        pick.ticker
                    )
                })?;
            if !seen.insert(&pick.ticker)
                || !(Decimal::ZERO..=Decimal::ONE_HUNDRED).contains(&pick.confidence)
                || pick.reason.trim().is_empty()
                || pick.reason.len() > 2_000
                || !positive(pick.trigger)
                || !positive(pick.max_entry)
                || pick.max_entry < pick.trigger
                || stop >= pick.trigger
                || pick.max_quantity == 0
            {
                return Err(format!(
                    "invalid or duplicate watchlist pick: {}",
                    pick.ticker
                ));
            }
            let thesis = &pick.entry_thesis;
            let mut statements = BTreeMap::from([(pick.reason.trim().to_uppercase(), "reason")]);
            for (name, value) in [
                ("entryThesis.setup", &thesis.setup),
                ("entryThesis.confirmation", &thesis.confirmation),
                ("entryThesis.invalidation", &thesis.invalidation),
                ("entryThesis.priorityRationale", &thesis.priority_rationale),
            ] {
                let length = value.encode_utf16().count();
                let error = if value.trim().is_empty() {
                    Some("must not be blank".to_owned())
                } else if length > 400 {
                    Some(format!("is {length} UTF-16 units; maximum 400"))
                } else {
                    statements
                        .insert(value.trim().to_uppercase(), name)
                        .map(|prior| format!("duplicates {prior}; use distinct evidence"))
                };
                if let Some(error) = error {
                    return Err(format!(
                        "Thesis not submitted: {} {name} {error}",
                        pick.ticker
                    ));
                }
            }
            if let Some(replacement) = &pick.replacement
                && (index != 0
                    || !bounded_text(&replacement.reason, 600)
                    || statements.contains_key(&replacement.reason.trim().to_uppercase())
                    || !context
                        .positions
                        .iter()
                        .any(|p| p.id == replacement.position_id && p.rotation_review_eligible))
            {
                return Err(format!(
                    "invalid replacement nomination for {}",
                    pick.ticker
                ));
            }
            Ok((pick, stop))
        })
        .collect()
}

fn observed(context: &Context, input: &SlotInput, ticker: &str) -> Result<Decimal, &'static str> {
    let quote = input
        .observations
        .get(ticker)
        .ok_or("missing_observation")?;
    let age = input.checked_at - quote.observed_at;
    let limit = input
        .max_observation_age_seconds
        .get(&quote.source)
        .ok_or("source_not_allowed")?;
    if !quote.execution_quality || !positive(quote.price) {
        return Err("unusable_observation");
    }
    if quote.observed_at < context.session.open || age < TimeDelta::zero() {
        return Err("observation_outside_session");
    }
    if age > TimeDelta::seconds(i64::from(*limit)) {
        return Err("stale_observation");
    }
    Ok(quote.price)
}

pub fn evaluate(
    context: &Context,
    selected: Option<&Selection>,
    input: &SlotInput,
) -> Result<Report, String> {
    context.validate_portfolio()?;
    let scheduled_at = context.scheduled_at(input.slot)?;
    if input.checked_at < scheduled_at
        || input.checked_at >= context.session.close
        || input.checked_at - scheduled_at >= TimeDelta::minutes(5)
    {
        return Err("check is outside the five-minute dry-run slot window".into());
    }

    let mut decisions = Vec::new();
    let mut cash = context.cash;
    let mut holdings = Decimal::ZERO;
    let mut all_marks_fresh = true;
    let mut at_risk = 0;
    let mut open_count = context.positions.len();
    let fee = context.cost_per_share_per_side;
    let risk_off = input.regime_current_for_session && matches!(input.regime, Regime::RiskOff);
    for position in &context.positions {
        let mut stop = position.current_stop;
        let outcome = match observed(context, input, &position.ticker) {
            Err(reason) => {
                all_marks_fresh = false;
                at_risk += usize::from(stop < position.entry);
                Decision::Skip { reason }
            }
            Ok(price) => {
                let previous_stop = stop;
                if !risk_off
                    && price > stop
                    && (stop >= position.entry
                        || price >= position.entry + (position.entry - position.initial_stop))
                {
                    stop = stop
                        .max(position.entry)
                        .max(position.completed_sma10.unwrap_or(stop));
                }
                let quantity = Decimal::from(position.quantity);
                if risk_off || price <= stop {
                    open_count -= 1;
                    cash += quantity * (price - fee);
                    Decision::WouldExit {
                        quantity: position.quantity,
                        price,
                        reason: if risk_off {
                            "risk_off_exit"
                        } else {
                            "stop_exit"
                        },
                    }
                } else {
                    holdings += quantity * price;
                    at_risk += usize::from(stop < position.entry);
                    if stop > previous_stop {
                        Decision::WouldRaiseStop { stop }
                    } else {
                        Decision::Hold
                    }
                }
            }
        };
        decisions.push(DecisionRow {
            ticker: position.ticker.clone(),
            outcome,
        });
    }

    // A bad or missing model plan must not prevent evaluation of existing stops.
    let (picks, plan_error) = match selected.map(|plan| validate_selection(context, plan)) {
        Some(Ok(picks)) => (picks, None),
        Some(Err(error)) => (Vec::new(), Some(error)),
        None => (Vec::new(), Some("no next-session plan".into())),
    };
    for (pick, stop) in picks {
        let outcome = (|| {
            let capacity = if input.regime_current_for_session {
                input.regime.capacity()
            } else {
                0
            };
            if capacity == 0 {
                return Err("regime_blocks_entry");
            }
            if !all_marks_fresh {
                return Err("equity_marks_incomplete");
            }
            let price = observed(context, input, &pick.ticker)?;
            if price < pick.trigger {
                return Err("trigger_not_reached");
            }
            if price > pick.max_entry {
                return Err("above_max_entry");
            }
            if at_risk >= capacity || open_count >= context.max_open_swing_positions {
                if pick.replacement.is_some() {
                    return Err("requires_server_rotation_check");
                }
                return Err(if at_risk >= capacity {
                    "no_at_risk_slot"
                } else {
                    "position_capacity"
                });
            }
            let loss_per_share = price - stop + fee * Decimal::TWO;
            let risk_budget = (cash + holdings) * Decimal::new(2, 2);
            let limit = Decimal::from(pick.max_quantity);
            let risk_quantity = capped_quantity(limit, risk_budget, loss_per_share);
            let cash_quantity = capped_quantity(limit, cash, price + fee);
            let mut quantity = risk_quantity.min(cash_quantity).to_u32().unwrap_or(0);
            if quantity > 0
                && (Decimal::from(quantity) * loss_per_share > risk_budget
                    || Decimal::from(quantity) * (price + fee) > cash)
            {
                quantity -= 1;
            }
            if quantity == 0 {
                if cash < price + fee && pick.replacement.is_some() {
                    return Err("requires_server_rotation_check");
                }
                return Err("unaffordable_or_risk_too_high");
            }
            let units = Decimal::from(quantity);
            cash -= units * (price + fee);
            holdings += units * price;
            at_risk += 1;
            open_count += 1;
            Ok(Decision::WouldEnter {
                quantity,
                price,
                stop,
                planned_loss: units * loss_per_share,
            })
        })()
        .unwrap_or_else(|reason| Decision::Skip { reason });
        decisions.push(DecisionRow {
            ticker: pick.ticker.clone(),
            outcome,
        });
    }

    Ok(Report {
        dry_run: true,
        trading_writes: 0,
        scheduled_at,
        plan_error,
        decisions,
    })
}

fn capped_quantity(limit: Decimal, budget: Decimal, unit_cost: Decimal) -> Decimal {
    if budget <= Decimal::ZERO {
        Decimal::ZERO
    } else if limit * unit_cost <= budget {
        limit
    } else {
        (budget / unit_cost).floor().min(limit)
    }
}
