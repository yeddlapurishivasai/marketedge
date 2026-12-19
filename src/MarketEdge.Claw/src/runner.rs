use std::{
    collections::{BTreeSet, VecDeque},
    error::Error,
    time::Duration,
};

use chrono::{DateTime, NaiveDate, TimeDelta, Utc};
use chrono_tz::{America::New_York, Asia::Kolkata};
use marketedge_swing_shadow::{
    Market, Session, Slot,
    providers::{PriceBasis, PriceSource},
    valid_ticker,
};
use rust_decimal::Decimal;
use serde::{Deserialize, Serialize};
use tokio::time::{Instant, MissedTickBehavior};
use uuid::Uuid;

use crate::auth::{Access, ApiClient, ApiError};

mod entry_check;
pub(super) use entry_check::check_entries;
mod feed;
pub(super) use feed::ConnectedFeed;
use feed::QuoteFeed;

const POLL: Duration = Duration::from_secs(15);
const MAX_QUOTE_PASS: Duration = Duration::from_secs(30);
const MAX_QUOTE_AGE: TimeDelta = TimeDelta::minutes(6);
const SLOT_WINDOW: TimeDelta = TimeDelta::minutes(5);
const MAX_TICKERS: usize = 150;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct State {
    portfolio: Portfolio,
    positions: Vec<Position>,
    watchlist: Vec<WatchItem>,
    #[serde(deserialize_with = "Option::deserialize")]
    session: Option<StateSession>,
    current_run: Option<Receipt>,
    regime: String,
    regime_current_for_session: bool,
    revision: i32,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Portfolio {
    id: Uuid,
    market: Market,
    strategy: String,
    archived: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StateSession {
    date: NaiveDate,
    open: DateTime<Utc>,
    close: DateTime<Utc>,
}

impl StateSession {
    fn valid_for(&self, market: Market) -> bool {
        let zone = exchange_time(market);
        self.open < self.close
            && self.open.with_timezone(&zone).date_naive() == self.date
            && self.close.with_timezone(&zone).date_naive() == self.date
    }
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct Receipt {
    status: String,
    run_id: Uuid,
    session: NaiveDate,
    window_start: DateTime<Utc>,
    slot: RunSlot,
    revision: i32,
    actions: Vec<serde_json::Value>,
}

impl Receipt {
    fn matches(&self, session: &Session, window: DateTime<Utc>) -> bool {
        self.window_start == window
            && self.session == session.date
            && !self.run_id.is_nil()
            && self.revision > 0
            && matches!(self.status.as_str(), "processed" | "already_processed")
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Position {
    ticker: String,
    status: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct WatchItem {
    ticker: String,
    target_session: NaiveDate,
    first_session: NaiveDate,
    last_session: NaiveDate,
    status: String,
    trigger: Option<Decimal>,
    max_entry: Option<Decimal>,
}

#[derive(Clone, Copy, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
enum RunSlot {
    Morning,
    Afternoon,
    Intraday,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ObservationRow {
    ticker: String,
    #[serde(serialize_with = "rust_decimal::serde::arbitrary_precision::serialize")]
    price: Decimal,
    observed_at: DateTime<Utc>,
    source: PriceSource,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Tick {
    request_id: Uuid,
    revision: i32,
    slot: RunSlot,
    observations: Vec<ObservationRow>,
    window_start: DateTime<Utc>,
}

fn request_id(portfolio: Uuid, date: NaiveDate, window: DateTime<Utc>) -> Uuid {
    let key = format!("marketedge.paper/{date}/window/{}", window.timestamp());
    Uuid::new_v5(&portfolio, key.as_bytes())
}

fn exchange_time(market: Market) -> chrono_tz::Tz {
    match market {
        Market::India => Kolkata,
        Market::Us => New_York,
    }
}

impl State {
    fn matches_portfolio(&self, portfolio: Uuid) -> bool {
        self.portfolio.id == portfolio
            && self.portfolio.strategy == "long_swing"
            && self.revision > 0
    }

    fn active_session(&self, now: DateTime<Utc>) -> Option<Session> {
        let session = self.session.as_ref()?;
        if self.portfolio.archived
            || now < session.open
            || now >= session.close
            || !session.valid_for(self.portfolio.market)
        {
            return None;
        }
        Some(Session {
            date: session.date,
            open: session.open,
            close: session.close,
        })
    }

    fn entry_regime_permitted(&self) -> bool {
        self.regime_current_for_session
            && matches!(
                self.regime.as_str(),
                "risk_on" | "selective_risk_on" | "caution" | "mixed"
            )
    }

    fn current_watchlist(&self, date: NaiveDate) -> impl Iterator<Item = &WatchItem> {
        self.watchlist.iter().filter(move |item| {
            item.status == "active"
                && item.target_session == date
                && item.first_session <= date
                && date <= item.last_session
        })
    }

    fn held_tickers(&self) -> impl Iterator<Item = &String> {
        self.positions
            .iter()
            .filter(|position| position.status == "open")
            .map(|position| &position.ticker)
    }

    fn scheduled_tickers(&self, date: NaiveDate, mode: Mode) -> Vec<String> {
        // Quote holdings first even when the regime blocks new entries.
        let mut seen = BTreeSet::new();
        let held = self.held_tickers();
        let entries = self
            .current_watchlist(date)
            .filter(|_| mode == Mode::Observe || self.entry_regime_permitted())
            .map(|item| &item.ticker);
        held.chain(entries)
            .filter(|ticker| valid_ticker(ticker) && seen.insert(*ticker))
            .take(MAX_TICKERS)
            .cloned()
            .collect()
    }
}

fn scheduled_slot(
    session: &Session,
    market: Market,
    now: DateTime<Utc>,
) -> Option<(RunSlot, DateTime<Utc>)> {
    if now < session.open || now >= session.close {
        return None;
    }
    [
        (RunSlot::Morning, Slot::Morning),
        (RunSlot::Afternoon, Slot::Afternoon),
    ]
    .into_iter()
    .find_map(|(run, slot)| {
        let scheduled = session.scheduled_at(market, slot).ok()?;
        inside_slot_window(session, scheduled, now).then_some((run, scheduled))
    })
}

fn fresh(observation: &ObservationRow, session: &Session, now: DateTime<Utc>) -> bool {
    observation.observed_at > session.open
        && observation.observed_at <= now
        && observation.observed_at < session.close
        && now - observation.observed_at <= MAX_QUOTE_AGE
        && observation.price > Decimal::ZERO
        && observation.price <= Decimal::from(1_000_000_000)
}

async fn get_quote(
    api: &ApiClient,
    feed: &impl QuoteFeed,
    market: Market,
    ticker: &str,
    session: &Session,
    window: DateTime<Utc>,
    clock: impl Fn() -> DateTime<Utc>,
) -> Result<Option<ObservationRow>, ApiError> {
    let now = clock();
    if !inside_slot_window(session, window, now) {
        return Ok(None);
    }
    let Some(observation) = feed.latest(api, market, ticker, now, window).await? else {
        return Ok(None);
    };
    if observation.basis != PriceBasis::Unadjusted
        || !observation.completed
        || observation.interval_seconds != 300
        || market == Market::Us && observation.source != PriceSource::Yahoo
        || market == Market::India
            && (observation.observed_at != window
                || observation.source == PriceSource::Yahoo
                    && observation.fallback_reason.is_none())
    {
        return Ok(None);
    }
    let row = ObservationRow {
        ticker: ticker.to_owned(),
        price: match observation.source {
            PriceSource::Zerodha | PriceSource::Sahi => observation.price,
            PriceSource::Yahoo => observation.price.round_dp(6),
        },
        observed_at: observation.observed_at,
        source: observation.source,
    };
    Ok(fresh(&row, session, clock()).then_some(row))
}

fn inside_slot_window(session: &Session, scheduled: DateTime<Utc>, now: DateTime<Utc>) -> bool {
    now >= session.open && now < session.close && now >= scheduled && now - scheduled < SLOT_WINDOW
}

async fn scan_slot(
    api: &ApiClient,
    feed: &impl QuoteFeed,
    market: Market,
    tickers: &[String],
    session: &Session,
    scheduled: DateTime<Utc>,
    clock: impl Fn() -> DateTime<Utc> + Copy,
) -> Result<(DateTime<Utc>, Option<Vec<ObservationRow>>), ApiError> {
    let deadline = Instant::now() + MAX_QUOTE_PASS;
    let mut rows = Vec::new();
    for ticker in tickers {
        if !inside_slot_window(session, scheduled, clock()) {
            break;
        }
        match tokio::time::timeout_at(
            deadline,
            get_quote(api, feed, market, ticker, session, scheduled, clock),
        )
        .await
        {
            Ok(result) => rows.extend(result?),
            Err(_) if market == Market::India => return Err(ApiError::Transport("candle scan")),
            Err(_) => break,
        }
    }
    let checked_at = clock();
    if !inside_slot_window(session, scheduled, checked_at) {
        return Ok((checked_at, None));
    }
    rows.retain(|row| fresh(row, session, checked_at));
    Ok((checked_at, Some(rows)))
}

#[derive(Default)]
struct Progress {
    completed: VecDeque<Uuid>,
}

impl Progress {
    fn remember(&mut self, id: Uuid) {
        if self.completed.len() == 256 {
            self.completed.pop_front();
        }
        self.completed.push_back(id);
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Mode {
    Execute,
    Observe,
}

#[derive(Deserialize, PartialEq, Eq)]
#[serde(tag = "mode", rename_all = "lowercase", deny_unknown_fields)]
pub(super) enum Invocation {
    Manual {},
    Scheduled {
        #[serde(rename = "expectedSession", deserialize_with = "session_date")]
        expected_session: NaiveDate,
        #[serde(rename = "expectedSlot")]
        expected_slot: Slot,
    },
}

fn session_date<'de, D: serde::Deserializer<'de>>(d: D) -> Result<NaiveDate, D::Error> {
    let text = String::deserialize(d)?;
    text.parse::<NaiveDate>()
        .ok()
        .filter(|date| text.len() == 10 && date.to_string() == text)
        .ok_or_else(|| serde::de::Error::custom("expected a YYYY-MM-DD session date"))
}

fn evaluation_window(session: &Session, now: DateTime<Utc>) -> Option<DateTime<Utc>> {
    let intervals = (now - session.open).num_seconds() / SLOT_WINDOW.num_seconds();
    (intervals > 0 && now < session.close)
        .then(|| session.open + TimeDelta::seconds(intervals * SLOT_WINDOW.num_seconds()))
}

async fn evaluate_and_submit(
    api: &ApiClient,
    feed: &impl QuoteFeed,
    state: &State,
    session: &Session,
    slot: RunSlot,
    window: DateTime<Utc>,
    clock: impl Fn() -> DateTime<Utc> + Copy,
) -> Result<serde_json::Value, String> {
    if let Some(receipt) = state
        .current_run
        .as_ref()
        .filter(|r| r.status == "already_processed" && r.matches(session, window))
    {
        return serde_json::to_value(receipt).map_err(|error| error.to_string());
    }
    let tickers = state.scheduled_tickers(session.date, Mode::Execute);
    let (_, rows) = scan_slot(
        api,
        feed,
        state.portfolio.market,
        &tickers,
        session,
        window,
        clock,
    )
    .await
    .map_err(|error| error.to_string())?;
    let mut observations = rows.ok_or("evaluation window elapsed")?;
    // Never use the preceding candle again if a provider lags just after rollover.
    observations.retain(|row| row.observed_at == window);
    let response = api
        .tick(&Tick {
            request_id: request_id(api.portfolio(), session.date, window),
            revision: state.revision,
            slot,
            observations,
            window_start: window,
        })
        .await
        .map_err(|error| error.to_string())?;
    let receipt: Receipt =
        serde_json::from_value(response).map_err(|_| "invalid Swing run receipt")?;
    if !receipt.matches(session, window) {
        return Err("Swing receipt does not match the evaluation window".into());
    }
    serde_json::to_value(receipt).map_err(|error| error.to_string())
}

pub(super) async fn run_once(
    api: &ApiClient,
    feed: &impl QuoteFeed,
    invocation: Invocation,
    clock: impl Fn() -> DateTime<Utc> + Copy,
) -> Result<serde_json::Value, String> {
    let state: State = api.state().await.map_err(|error| error.to_string())?;
    if !state.matches_portfolio(api.portfolio()) {
        return Err("agent state does not match the bound Long Swing PAPER portfolio".into());
    }
    if state.portfolio.archived {
        return Err("Swing portfolio is archived".into());
    }
    if state
        .session
        .as_ref()
        .is_some_and(|s| !s.valid_for(state.portfolio.market))
    {
        return Err("invalid exchange session in Swing state".into());
    }
    let now = clock();
    let Some(session) = state.active_session(now) else {
        return Ok(serde_json::json!({
            "status":"market_closed", "portfolioId":api.portfolio(), "market":state.portfolio.market,
            "message":"Outside market hours. I cannot update this paper portfolio. No trades were opened or closed.",
            "tradingWrites":0, "actions":[]
        }));
    };
    let window = evaluation_window(&session, now).ok_or("no completed session candle")?;
    let slot = match invocation {
        Invocation::Manual {} => RunSlot::Intraday,
        Invocation::Scheduled {
            expected_session,
            expected_slot,
        } => {
            let actual = scheduled_slot(&session, state.portfolio.market, now)
                .filter(|(_, scheduled)| *scheduled == window)
                .ok_or("outside scheduled Swing window")?
                .0;
            if expected_session != session.date
                || !matches!(
                    (actual, expected_slot),
                    (RunSlot::Morning, Slot::Morning) | (RunSlot::Afternoon, Slot::Afternoon)
                )
            {
                return Err(
                    "scheduled job does not match the current verified session and slot".into(),
                );
            }
            actual
        }
    };
    evaluate_and_submit(api, feed, &state, &session, slot, window, clock).await
}

async fn poll(
    api: &ApiClient,
    feed: &impl QuoteFeed,
    progress: &mut Progress,
    mode: Mode,
    clock: impl Fn() -> DateTime<Utc> + Copy,
) -> Result<(), Box<dyn Error>> {
    let state: State = api.state().await?;
    if !state.matches_portfolio(api.portfolio()) {
        return Err("agent state does not match the configured PAPER portfolio or strategy".into());
    }
    let now = clock();
    let Some(session) = state.active_session(now) else {
        return Ok(());
    };
    let market = state.portfolio.market;
    if let Some((slot, scheduled)) = scheduled_slot(&session, market, now) {
        let id = request_id(api.portfolio(), session.date, scheduled);
        if !progress.completed.contains(&id) {
            if mode == Mode::Observe {
                let tickers = state.scheduled_tickers(session.date, mode);
                let (send_at, rows) =
                    scan_slot(api, feed, market, &tickers, &session, scheduled, clock).await?;
                let Some(rows) = rows else {
                    return Ok(());
                };
                let accepted = rows.iter().map(|row| serde_json::json!({
                    "ticker": row.ticker, "source": row.source, "observedAt": row.observed_at,
                    "ageSeconds": (send_at - row.observed_at).num_seconds()
                })).collect::<Vec<_>>();
                let missing = tickers
                    .iter()
                    .filter(|ticker| !rows.iter().any(|row| &row.ticker == *ticker))
                    .collect::<Vec<_>>();
                println!(
                    "{}",
                    serde_json::json!({
                        "dryRun": true, "tradingWrites": 0, "market": market, "session": session.date,
                        "slot": slot, "scheduledAt": scheduled, "checkedAt": send_at, "observations": accepted,
                        "missingOrStale": missing
                    })
                );
            } else {
                evaluate_and_submit(api, feed, &state, &session, slot, scheduled, clock).await?;
            }
            progress.remember(id);
        }
    }
    Ok(())
}

pub(super) fn run(mode: Mode) -> Result<(), Box<dyn Error>> {
    let api = ApiClient::from_env(if mode == Mode::Observe {
        Access::Observe
    } else {
        Access::Execute
    })?;
    let feed = ConnectedFeed::from_env();
    crate::runtime()?.block_on(async {
        let mut progress = Progress::default();
        let mut timer = tokio::time::interval(POLL);
        timer.set_missed_tick_behavior(MissedTickBehavior::Delay);
        loop {
            timer.tick().await;
            if let Err(error) = poll(&api, &feed, &mut progress, mode, Utc::now).await {
                eprintln!("PAPER monitor: {error}");
            }
        }
    })
}

#[cfg(test)]
mod tests {
    use std::cell::{Cell, RefCell};

    use marketedge_swing_shadow::providers::{FeedQuality, Observation};
    use serde_json::{Value, json};

    use super::*;
    use crate::auth::mock;
    mod connected;

    fn time(value: &str) -> DateTime<Utc> {
        value.parse().unwrap()
    }

    struct MockFeed {
        stale: bool,
        requested: RefCell<Vec<String>>,
    }

    impl QuoteFeed for MockFeed {
        async fn latest(
            &self,
            _: &ApiClient,
            market: Market,
            ticker: &str,
            now: DateTime<Utc>,
            window: DateTime<Utc>,
        ) -> Result<Option<Observation>, ApiError> {
            assert_eq!(market, Market::India);
            self.requested.borrow_mut().push(ticker.into());
            Ok(Some(Observation {
                observed_at: if self.stale {
                    window - SLOT_WINDOW
                } else {
                    window
                },
                price: Decimal::new(1_234_567, 5),
                source: PriceSource::Zerodha,
                fetched_at: now,
                basis: PriceBasis::Unadjusted,
                quality: FeedQuality::LicensedHistorical,
                interval_seconds: 300,
                completed: true,
                fallback_reason: None,
            }))
        }
    }

    fn state(portfolio: Uuid, active_session: bool) -> Value {
        json!({
            "portfolio": {"id": portfolio, "market": "india", "strategy": "long_swing",
                "archived": false},
            "revision": 8,
            "positions": [{"id": Uuid::from_u128(2), "ticker": "HOLDING", "status": "open"}],
            "watchlist": [{"ticker": "WATCH", "status":"active", "targetSession":"2026-11-27",
                "firstSession":"2026-11-27", "lastSession":"2026-11-30",
                "trigger": 12.34567, "maxEntry": 13}],
            "commands": [{"id": Uuid::from_u128(3), "positionId": Uuid::from_u128(2), "status": "pending"}],
            "session": if active_session {
                json!({"date":"2026-11-27","open":"2026-11-27T03:45:00Z","close":"2026-11-27T10:00:00Z"})
            } else { Value::Null },
            "regime": "risk_on",
            "regimeCurrentForSession": true
        })
    }

    #[test]
    fn scheduled_tick_quotes_holdings_then_watchlist_and_close_is_portfolio_bound() {
        crate::runtime().unwrap().block_on(async {
            let portfolio = Uuid::from_u128(1);
            let mock = mock::server(move |request| {
                let path = format!("/api/portfolios/{portfolio}/agent");
                assert!(request.headers.contains("authorization: Bearer mock-token"));
                if request.line == format!("GET {path}/state HTTP/1.1") {
                    (200, String::new(), state(portfolio, true).to_string())
                } else {
                    assert_eq!(request.line, format!("POST {path}/tick HTTP/1.1"));
                    let body: Value = serde_json::from_str(&request.body).unwrap();
                    (200, String::new(), json!({"status":"processed","runId":body["requestId"],
                        "session":"2026-11-27","windowStart":body["windowStart"],"slot":body["slot"],
                        "revision":9,"actions":[]}).to_string())
                }
            })
            .await;
            let api = ApiClient::mock(mock.base.clone(), portfolio, Access::Execute);
            let feed = MockFeed {
                stale: false,
                requested: RefCell::default(),
            };
            let mut progress = Progress::default();
            let clock = || time("2026-11-27T04:16:00Z");
            for _ in 0..3 {
                poll(&api, &feed, &mut progress, Mode::Execute, clock)
                    .await
                    .unwrap();
            }
            assert_eq!(&*feed.requested.borrow(), &["HOLDING", "WATCH"]);
            let requests = mock.received.lock().unwrap();
            let payloads: Vec<Value> = requests
                .iter()
                .filter(|request| request.line.contains("/tick "))
                .map(|request| serde_json::from_str(&request.body).unwrap())
                .collect();
            assert_eq!(payloads.len(), 1);
            assert_eq!(payloads[0]["slot"], "morning");
            assert_eq!(payloads[0]["revision"], 8);
            assert!(payloads[0].get("commandId").is_none());
            assert_eq!(payloads[0]["observations"][0]["price"], json!(12.34567));
            assert_eq!(payloads[0]["windowStart"], "2026-11-27T04:15:00Z");
        });
    }

    #[test]
    fn legacy_state_bit_does_not_override_regime_or_protection() {
        let mut payload = state(Uuid::from_u128(1), true);
        payload["portfolio"]["enabled"] = json!(false); // Pre-upgrade API.
        let mut state: State = serde_json::from_value(payload).unwrap();
        let date = state.session.as_ref().unwrap().date;
        assert_eq!(
            state.scheduled_tickers(date, Mode::Execute),
            ["HOLDING", "WATCH"]
        );
        state.regime = "risk_off".into();
        assert_eq!(state.scheduled_tickers(date, Mode::Execute), ["HOLDING"]);
        state.regime = "mixed".into();
        assert_eq!(
            state.scheduled_tickers(date, Mode::Execute),
            ["HOLDING", "WATCH"]
        );
        state.regime_current_for_session = false;
        assert_eq!(state.scheduled_tickers(date, Mode::Execute), ["HOLDING"]);
    }

    #[test]
    fn legacy_monitors_reject_other_strategies_before_fetching_quotes_or_posting() {
        crate::runtime().unwrap().block_on(async {
            let portfolio = Uuid::from_u128(1);
            let mock = mock::server(move |request| {
                assert!(request.line.starts_with("GET "));
                let mut payload = state(portfolio, true);
                payload["portfolio"]["strategy"] = json!("long_intraday");
                (200, String::new(), payload.to_string())
            })
            .await;
            let feed = MockFeed {
                stale: false,
                requested: RefCell::default(),
            };
            for (mode, access) in [
                (Mode::Execute, Access::Execute),
                (Mode::Observe, Access::Observe),
            ] {
                let api = ApiClient::mock(mock.base.clone(), portfolio, access);
                let error = poll(&api, &feed, &mut Progress::default(), mode, || {
                    time("2026-11-27T04:16:00Z")
                })
                .await
                .unwrap_err();
                assert!(error.to_string().contains("strategy"));
            }
            assert!(feed.requested.borrow().is_empty());
        });
    }

    #[test]
    fn pending_close_never_triggers_an_automatic_run_between_slots_or_after_close() {
        crate::runtime().unwrap().block_on(async {
            let portfolio = Uuid::from_u128(1);
            let mut open = true;
            let mock = mock::server(move |request| {
                assert!(request.line.starts_with("GET "));
                let body = state(portfolio, open).to_string();
                open = false;
                (200, String::new(), body)
            })
            .await;
            let api = ApiClient::mock(mock.base.clone(), portfolio, Access::Execute);
            let feed = MockFeed {
                stale: true,
                requested: RefCell::default(),
            };
            let clock = || time("2026-11-27T05:30:00Z");
            for _ in 0..2 {
                poll(&api, &feed, &mut Progress::default(), Mode::Execute, clock)
                    .await
                    .unwrap();
            }

            assert!(feed.requested.borrow().is_empty());
            assert_eq!(mock.received.lock().unwrap().len(), 3);
        });
    }

    #[test]
    fn shadow_mode_observes_current_watchlist_without_posting_ticks_or_commands() {
        crate::runtime().unwrap().block_on(async {
            let portfolio = Uuid::from_u128(1);
            let mock = mock::server(move |request| {
                assert!(request.line.starts_with("GET "));
                let mut payload = state(portfolio, true);
                payload["watchlist"].as_array_mut().unwrap().push(json!({
                    "ticker":"OLD","status":"active","targetSession":"2026-11-26",
                    "firstSession":"2026-11-26","lastSession":"2026-11-30"
                }));
                (200, String::new(), payload.to_string())
            })
            .await;
            let api = ApiClient::mock(mock.base.clone(), portfolio, Access::Observe);
            let feed = MockFeed {
                stale: false,
                requested: RefCell::default(),
            };
            let mut progress = Progress::default();
            let clock = || time("2026-11-27T04:16:00Z");
            for _ in 0..2 {
                poll(&api, &feed, &mut progress, Mode::Observe, clock)
                    .await
                    .unwrap();
            }
            assert_eq!(&*feed.requested.borrow(), &["HOLDING", "WATCH"]);
            assert!(api.tick(&json!({"not":"a real tick"})).await.is_err());
            let requests = mock.received.lock().unwrap();
            let lines = requests
                .iter()
                .map(|request| request.line.as_str())
                .collect::<Vec<_>>();
            let state_request = format!("GET /api/portfolios/{portfolio}/agent/state HTTP/1.1");
            assert_eq!(
                lines,
                ["POST /token HTTP/1.1", &state_request, &state_request]
            );
        });
    }

    #[test]
    fn entry_check_filters_current_watchlist_and_reports_bands_without_writes() {
        crate::runtime().unwrap().block_on(async {
            let portfolio = Uuid::from_u128(1);
            let mut payload = state(portfolio, true);
            let item = payload["watchlist"][0].clone();
            let mut watchlist = vec![item.clone()];
            for ticker in [
                "HIGH", "LOW", "YAHOO", "STALE", "HOLDING", "INVALID", "OLD", "NEXT", "EXPIRED",
                "INACTIVE", "../BAD", "WATCH",
            ] {
                let mut row = item.clone();
                row["ticker"] = json!(ticker);
                match ticker {
                    "HIGH" => {
                        row["trigger"] = json!(11);
                        row["maxEntry"] = json!(12);
                    }
                    "LOW" => row["trigger"] = json!(12.345671),
                    "INVALID" => row["maxEntry"] = json!(1),
                    "OLD" => row["targetSession"] = json!("2026-11-26"),
                    "NEXT" => row["targetSession"] = json!("2026-11-30"),
                    "EXPIRED" => row["lastSession"] = json!("2026-11-26"),
                    "INACTIVE" => row["status"] = json!("converted"),
                    _ => {}
                }
                watchlist.push(row);
            }
            payload["watchlist"] = json!(watchlist);
            let expected = format!("GET /api/portfolios/{portfolio}/agent/state HTTP/1.1");
            let mock = mock::server(move |request| {
                assert_eq!(request.line, expected);
                (200, String::new(), payload.to_string())
            })
            .await;
            let api = ApiClient::mock(mock.base.clone(), portfolio, Access::Observe);

            struct MixedFeed(MockFeed);
            impl QuoteFeed for MixedFeed {
                async fn latest(
                    &self,
                    api: &ApiClient,
                    market: Market,
                    ticker: &str,
                    now: DateTime<Utc>,
                    not_before: DateTime<Utc>,
                ) -> Result<Option<Observation>, ApiError> {
                    let mut row = self
                        .0
                        .latest(api, market, ticker, now, not_before)
                        .await?
                        .unwrap();
                    if ticker == "STALE" {
                        row.observed_at -= TimeDelta::minutes(6);
                    } else if ticker == "YAHOO" {
                        row.source = PriceSource::Yahoo;
                    }
                    Ok(Some(row))
                }
            }
            let feed = MixedFeed(MockFeed {
                stale: false,
                requested: RefCell::default(),
            });
            let report = check_entries(&api, &feed, || time("2026-11-27T04:16:00Z")).await;
            assert!(!report.failed());
            let result = json!(report);
            assert_eq!(result["portfolioId"], json!(portfolio));
            assert_eq!(result["slot"], "morning");
            assert_eq!(result["session"], "2026-11-27");
            assert_eq!(result["scheduledAt"], "2026-11-27T04:15:00Z");
            assert_eq!(result["checkedAt"], "2026-11-27T04:16:00Z");
            assert_eq!(result["dryRun"], true);
            assert_eq!(result["tradingWrites"], 0);
            assert_eq!(result["executionAuthorized"], false);
            assert_eq!(result["riskEvaluated"], false);
            assert_eq!(result["reason"], "checked");
            assert_eq!(result["missingOrStale"], json!(["YAHOO", "STALE"]));
            let candidates = result["candidates"].as_array().unwrap();
            assert_eq!(candidates.len(), 7);
            assert_eq!(candidates[0]["observation"]["price"], json!(12.34567));
            assert_eq!(candidates[0]["observation"]["source"], "zerodha");
            assert_eq!(
                candidates[0]["observation"]["observedAt"],
                "2026-11-27T04:15:00Z"
            );
            assert_eq!(candidates[0]["priceBandResult"], "in_band");
            assert_eq!(candidates[1]["priceBandResult"], "above_max_entry");
            assert_eq!(candidates[2]["priceBandResult"], "below_trigger");
            assert_eq!(candidates[3]["reason"], "missing_or_stale_quote");
            assert!(candidates[3]["observation"].is_null());
            assert_eq!(candidates[4]["reason"], "missing_or_stale_quote");
            assert!(candidates[4]["observation"].is_null());
            assert_eq!(candidates[5]["reason"], "already_held");
            assert_eq!(candidates[6]["reason"], "invalid_price_band");
            assert_eq!(
                &*feed.0.requested.borrow(),
                &["WATCH", "HIGH", "LOW", "YAHOO", "STALE"]
            );
            let requests = mock.received.lock().unwrap();
            assert_eq!(requests.len(), 2);
            assert_eq!(requests[0].line, "POST /token HTTP/1.1");
            assert!(requests[1].line.starts_with("GET "));
        });
    }

    #[test]
    fn entry_check_blocks_before_quotes_when_state_or_schedule_is_not_ready() {
        crate::runtime().unwrap().block_on(async {
            let portfolio = Uuid::from_u128(1);
            let feed = MockFeed {
                stale: false,
                requested: RefCell::default(),
            };
            let cases = [
                ("market_closed", "session", Value::Null),
                (
                    "no_current_watchlist",
                    "watchlist/0/targetSession",
                    json!("2026-11-26"),
                ),
                ("outside_scheduled_slot", "", Value::Null),
                (
                    "regime_unavailable",
                    "regimeCurrentForSession",
                    json!(false),
                ),
                ("regime_blocks_entries", "regime", json!("risk_off")),
                ("portfolio_archived", "portfolio/archived", json!(true)),
                ("state_mismatch", "portfolio/id", json!(Uuid::from_u128(2))),
                (
                    "state_mismatch",
                    "portfolio/strategy",
                    json!("long_intraday"),
                ),
                ("state_mismatch", "revision", json!(0)),
                ("state_unavailable", "", Value::Null),
            ];
            for (reason, field, value) in cases {
                let mut payload = state(portfolio, true);
                if !field.is_empty() {
                    *payload.pointer_mut(&format!("/{field}")).unwrap() = value;
                }
                let mock = mock::server(move |request| {
                    assert!(request.line.starts_with("GET "));
                    let status = if reason == "state_unavailable" {
                        503
                    } else {
                        200
                    };
                    (status, String::new(), payload.to_string())
                })
                .await;
                let api = ApiClient::mock(mock.base.clone(), portfolio, Access::Observe);
                let report = check_entries(&api, &feed, || {
                    time(if reason == "outside_scheduled_slot" {
                        "2026-11-27T04:20:00Z"
                    } else {
                        "2026-11-27T04:16:00Z"
                    })
                })
                .await;
                assert_eq!(
                    report.failed(),
                    matches!(reason, "state_mismatch" | "state_unavailable")
                );
                let result = json!(report);
                assert_eq!(result["reason"], reason);
                assert_eq!(result["candidates"], json!([]));
                assert_eq!(result["tradingWrites"], 0);
                assert_eq!(mock.received.lock().unwrap().len(), 2);
            }
            assert!(feed.requested.borrow().is_empty());
        });
    }

    #[test]
    fn entry_check_discloses_no_usable_quotes_and_drops_results_at_slot_end() {
        crate::runtime().unwrap().block_on(async {
            let portfolio = Uuid::from_u128(1);
            let mock = mock::server(move |request| {
                assert!(request.line.starts_with("GET "));
                (200, String::new(), state(portfolio, true).to_string())
            })
            .await;
            let api = ApiClient::mock(mock.base.clone(), portfolio, Access::Observe);
            let stale = MockFeed {
                stale: true,
                requested: RefCell::default(),
            };
            let clock = || time("2026-11-27T04:19:59Z");
            let report = json!(check_entries(&api, &stale, clock).await);
            assert_eq!(report["reason"], "no_fresh_quotes");
            assert_eq!(report["missingOrStale"], json!(["WATCH"]));
            assert!(report["candidates"][0]["observation"].is_null());

            let fresh = MockFeed {
                stale: false,
                requested: RefCell::default(),
            };
            let checks = Cell::new(0);
            let report = json!(
                check_entries(&api, &fresh, || {
                    let call = checks.get();
                    checks.set(call + 1);
                    // The quote was fresh when collected, but the slot elapsed before publication.
                    if call < 4 {
                        clock()
                    } else {
                        time("2026-11-27T04:20:00Z")
                    }
                })
                .await
            );
            assert_eq!(report["reason"], "outside_scheduled_slot");
            assert_eq!(report["candidates"], json!([]));
            assert_eq!(report["missingOrStale"], json!([]));
            assert_eq!(&*fresh.requested.borrow(), &["WATCH"]);
            assert_eq!(mock.received.lock().unwrap().len(), 3);
        });
    }

    #[test]
    fn manual_run_reuses_current_receipt_without_feeds_and_advances_on_the_next_candle() {
        crate::runtime().unwrap().block_on(async {
            let portfolio = Uuid::from_u128(1);
            let mut last = Value::Null;
            let mock = mock::server(move |req| {
                if req.line.starts_with("GET ") {
                    let mut state = state(portfolio, true);
                    state["watchlist"] = json!([]);
                    state["currentRun"] = last.clone();
                    (200, String::new(), state.to_string())
                } else {
                    let body: Value = serde_json::from_str(&req.body).unwrap();
                    assert_eq!(body["observations"].as_array().unwrap().len(), 1);
                    assert_eq!(body["observations"][0]["ticker"], "HOLDING");
                    let result = json!({"status":"processed", "runId":body["requestId"],"revision":9,
                        "slot":body["slot"],"session":"2026-11-27","windowStart":body["windowStart"],
                        "actions":[{"kind":"exit","reason":"user_close","ticker":"HOLDING"}]});
                    last = result.clone();
                    last["status"] = json!("already_processed");
                    (200, String::new(), result.to_string())
                }
            }).await;
            let feed = MockFeed { stale: false, requested: RefCell::default() };
            let api = ApiClient::mock(mock.base.clone(), portfolio, Access::Execute);
            let a = || time("2026-11-27T05:01:00Z");
            let b = || time("2026-11-27T05:06:00Z");
            let first = run_once(&api, &feed, Invocation::Manual {}, a).await.unwrap();
            let replay = run_once(&api, &feed, Invocation::Manual {}, a).await.unwrap();
            let second = run_once(&api, &feed, Invocation::Manual {}, b).await.unwrap();
            assert_eq!(first["runId"], replay["runId"]);
            assert_eq!(first["actions"], replay["actions"]);
            assert_eq!(replay["status"], "already_processed");
            assert_ne!(first["runId"], second["runId"]);
            let scheduled = |date: &str, slot| Invocation::Scheduled {
                expected_session: date.parse().unwrap(), expected_slot: slot };
            assert!(run_once(&api, &feed, scheduled("2026-11-27",Slot::Morning), a).await.is_err());
            let afternoon = || time("2026-11-27T09:31:00Z");
            assert!(run_once(&api, &feed, scheduled("2026-11-26",Slot::Afternoon), afternoon).await.is_err());
            assert!(run_once(&api, &feed, scheduled("2026-11-27",Slot::Morning), afternoon).await.is_err());
            assert_eq!(run_once(&api, &feed, scheduled("2026-11-27",Slot::Afternoon), afternoon)
                .await.unwrap()["slot"], "afternoon");
            for timestamp in ["2026-11-27T03:44:59Z","2026-11-27T10:00:00Z"] {
                let result = run_once(&api, &feed, Invocation::Manual {}, || time(timestamp)).await.unwrap();
                assert_eq!(result["status"], "market_closed");
            }
            assert_eq!(run_once(&api, &feed, Invocation::Manual {}, || time("2026-11-27T03:49:59Z"))
                .await.unwrap_err(), "no completed session candle");
            assert_eq!(&*feed.requested.borrow(), &["HOLDING","HOLDING","HOLDING"]);
        });
    }

    #[test]
    fn us_uses_verified_early_close_and_does_not_catch_up_a_missed_slot() {
        let session = Session {
            date: "2026-11-27".parse().unwrap(),
            open: time("2026-11-27T14:30:00Z"),
            close: time("2026-11-27T18:00:00Z"),
        };
        assert!(scheduled_slot(&session, Market::Us, time("2026-11-27T15:15:00Z")).is_none());
        assert!(matches!(
            scheduled_slot(&session, Market::Us, time("2026-11-27T17:31:00Z")),
            Some((RunSlot::Afternoon, _))
        ));
        assert!(scheduled_slot(&session, Market::Us, time("2026-11-27T18:00:00Z")).is_none());
    }
}
