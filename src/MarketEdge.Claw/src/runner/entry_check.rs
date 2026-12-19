use super::{
    ApiClient, ApiError, BTreeSet, DateTime, Decimal, MAX_TICKERS, Market, NaiveDate,
    ObservationRow, PriceSource, QuoteFeed, RunSlot, Serialize, State, Utc, Uuid, WatchItem,
    scan_slot, scheduled_slot, valid_ticker,
};

#[derive(Clone, Copy, Serialize)]
#[serde(rename_all = "snake_case")]
enum Reason {
    StateUnavailable,
    StateMismatch,
    PortfolioArchived,
    MarketClosed,
    NoCurrentWatchlist,
    OutsideScheduledSlot,
    RegimeUnavailable,
    RegimeBlocksEntries,
    NoEntryCandidates,
    FeedUnavailable,
    NoFreshQuotes,
    Checked,
    #[serde(untagged)]
    CandleProblem(&'static str),
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct EntryCheck {
    dry_run: bool,
    trading_writes: u8,
    execution_authorized: bool,
    risk_evaluated: bool,
    portfolio_id: Uuid,
    market: Option<Market>,
    session: Option<NaiveDate>,
    slot: Option<RunSlot>,
    scheduled_at: Option<DateTime<Utc>>,
    checked_at: DateTime<Utc>,
    regime: Option<String>,
    regime_current_for_session: Option<bool>,
    reason: Reason,
    candidates: Vec<Candidate>,
    missing_or_stale: Vec<String>,
}

impl EntryCheck {
    pub(crate) fn failed(&self) -> bool {
        matches!(
            self.reason,
            Reason::StateUnavailable
                | Reason::StateMismatch
                | Reason::CandleProblem(_)
                | Reason::FeedUnavailable
        )
    }

    fn with_reason(mut self, reason: Reason) -> Self {
        self.reason = reason;
        self
    }
}

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum CandidateReason {
    AlreadyHeld,
    InvalidPriceBand,
    MissingOrStaleQuote,
    YahooObservationOnly,
    Observed,
}

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum PriceBandResult {
    BelowTrigger,
    InBand,
    AboveMaxEntry,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PriceBand {
    #[serde(serialize_with = "rust_decimal::serde::arbitrary_precision::serialize")]
    trigger: Decimal,
    #[serde(serialize_with = "rust_decimal::serde::arbitrary_precision::serialize")]
    max_entry: Decimal,
}

impl PriceBand {
    fn from_watch_item(item: &WatchItem) -> Option<Self> {
        let trigger = item.trigger?;
        let max_entry = item.max_entry?;
        (trigger > Decimal::ZERO
            && trigger <= max_entry
            && max_entry <= Decimal::from(1_000_000_000))
        .then_some(Self { trigger, max_entry })
    }

    fn compare(&self, price: Decimal) -> PriceBandResult {
        if price < self.trigger {
            PriceBandResult::BelowTrigger
        } else if price > self.max_entry {
            PriceBandResult::AboveMaxEntry
        } else {
            PriceBandResult::InBand
        }
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Candidate {
    ticker: String,
    band: Option<PriceBand>,
    price_band_result: Option<PriceBandResult>,
    observation: Option<ObservationRow>,
    reason: CandidateReason,
}

pub(crate) async fn check_entries(
    api: &ApiClient,
    feed: &impl QuoteFeed,
    clock: impl Fn() -> DateTime<Utc> + Copy,
) -> EntryCheck {
    let state = api.state::<State>().await;
    let mut report = EntryCheck {
        dry_run: true,
        trading_writes: 0,
        execution_authorized: false,
        risk_evaluated: false,
        portfolio_id: api.portfolio(),
        market: None,
        session: None,
        slot: None,
        scheduled_at: None,
        checked_at: clock(),
        regime: None,
        regime_current_for_session: None,
        reason: Reason::StateUnavailable,
        candidates: Vec::new(),
        missing_or_stale: Vec::new(),
    };
    let state = match state {
        Ok(state) => state,
        Err(error) => {
            eprintln!("PAPER entry check: {error}");
            return report;
        }
    };
    if !state.matches_portfolio(api.portfolio()) {
        return report.with_reason(Reason::StateMismatch);
    }
    let market = state.portfolio.market;
    report.market = Some(market);
    if state.portfolio.archived {
        return report.with_reason(Reason::PortfolioArchived);
    }
    let Some(session) = state.active_session(report.checked_at) else {
        return report.with_reason(Reason::MarketClosed);
    };
    report.session = Some(session.date);
    report.regime = Some(state.regime.clone());
    report.regime_current_for_session = Some(state.regime_current_for_session);
    let schedule = scheduled_slot(&session, market, report.checked_at);
    if let Some((slot, scheduled)) = schedule {
        report.slot = Some(slot);
        report.scheduled_at = Some(scheduled);
    }
    let mut seen = BTreeSet::new();
    let watchlist = state
        .current_watchlist(session.date)
        .filter(|item| valid_ticker(&item.ticker) && seen.insert(&item.ticker))
        .take(MAX_TICKERS)
        .collect::<Vec<_>>();
    if watchlist.is_empty() {
        return report.with_reason(Reason::NoCurrentWatchlist);
    }
    let Some((_, scheduled)) = schedule else {
        return report.with_reason(Reason::OutsideScheduledSlot);
    };
    if !state.regime_current_for_session {
        return report.with_reason(Reason::RegimeUnavailable);
    }
    if !state.entry_regime_permitted() {
        return report.with_reason(Reason::RegimeBlocksEntries);
    }

    let held = state.held_tickers().collect::<BTreeSet<_>>();
    let mut tickers = Vec::new();
    for item in watchlist {
        let band = PriceBand::from_watch_item(item);
        let reason = if held.contains(&item.ticker) {
            CandidateReason::AlreadyHeld
        } else if band.is_none() {
            CandidateReason::InvalidPriceBand
        } else {
            tickers.push(item.ticker.clone());
            CandidateReason::MissingOrStaleQuote
        };
        report.candidates.push(Candidate {
            ticker: item.ticker.clone(),
            band,
            price_band_result: None,
            observation: None,
            reason,
        });
    }
    if tickers.is_empty() {
        return report.with_reason(Reason::NoEntryCandidates);
    }
    let (checked_at, rows) =
        match scan_slot(api, feed, market, &tickers, &session, scheduled, clock).await {
            Ok(scan) => scan,
            Err(error) => {
                eprintln!("PAPER entry check: {error}");
                report.checked_at = clock();
                report.candidates.clear();
                return report.with_reason(match error {
                    ApiError::CandleProblem(code) => Reason::CandleProblem(code),
                    _ => Reason::FeedUnavailable,
                });
            }
        };
    report.checked_at = checked_at;
    let Some(rows) = rows else {
        report.candidates.clear();
        return report.with_reason(if state.active_session(checked_at).is_none() {
            Reason::MarketClosed
        } else {
            Reason::OutsideScheduledSlot
        });
    };
    report.reason = if rows.is_empty() {
        Reason::NoFreshQuotes
    } else {
        Reason::Checked
    };
    // Both the candidate list and the observations retain watchlist order.
    let mut rows = rows.into_iter().peekable();
    for candidate in &mut report.candidates {
        if !matches!(candidate.reason, CandidateReason::MissingOrStaleQuote) {
            continue;
        }
        if let Some(row) = rows.next_if(|row| row.ticker == candidate.ticker) {
            candidate.price_band_result =
                candidate.band.as_ref().map(|band| band.compare(row.price));
            // The read-only state does not expose the API's Yahoo fill opt-in.
            candidate.reason = match row.source {
                PriceSource::Yahoo => CandidateReason::YahooObservationOnly,
                PriceSource::Zerodha | PriceSource::Sahi => CandidateReason::Observed,
            };
            candidate.observation = Some(row);
        } else {
            report.missing_or_stale.push(candidate.ticker.clone());
        }
    }
    report
}
