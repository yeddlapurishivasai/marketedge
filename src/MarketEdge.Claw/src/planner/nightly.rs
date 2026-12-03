use super::*;
use marketedge_swing_shadow::{Candle, EntryThesis};
use rust_decimal::Decimal;

const REVIEW: &str = include_str!("../../prompts/long-swing-review.md");
const MAX_PENDING: usize = 30;
// The compact screen returns at most ten symbols; reserve most output for the
// complete review while keeping a representative 237-stock run within USD 0.15.
const BUDGET: Budget = Budget {
    hard: HARD,
    first_output: 1_024,
    final_output: 5_888,
};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Pending {
    watch_item_id: Uuid,
    ticker: String,
    rank: u32,
    review_priority: Option<u32>,
    trigger: Decimal,
    max_entry: Decimal,
    stop: Decimal,
    max_quantity: u32,
    first_session: NaiveDate,
    last_session: NaiveDate,
    review_state: String,
    #[serde(rename = "entryThesis")]
    _entry_thesis: Option<EntryThesis>,
    evidence_available: bool,
    completed_bar_session: Option<NaiveDate>,
    completed_close: Option<Decimal>,
    daily_candles: Vec<Candle>,
    candidate: Option<Value>,
}

impl Pending {
    fn available(&self, as_of: NaiveDate) -> bool {
        self.evidence_available
            && self._entry_thesis.is_some()
            && self.daily_candles.len() >= 5
            && self.completed_bar_session == Some(as_of)
            && self.completed_close.is_some_and(|close| {
                self.daily_candles.iter().any(|bar| bar.0 == as_of && bar.4 == close)
            })
    }
}

#[derive(Clone, Copy, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
enum Decision {
    Keep,
    WaitForRetest,
    Suspend,
    Retire,
    ReviewUnavailable,
}

impl Decision {
    fn actionable(self) -> bool {
        matches!(self, Self::Keep | Self::WaitForRetest)
    }
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct ReviewDecision {
    watch_item_id: Uuid,
    ticker: String,
    decision: Decision,
    reason: String,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Reply {
    snapshot_id: String,
    portfolio_id: String,
    target_session: NaiveDate,
    watchlist: Vec<Pick>,
    reviews: Vec<ReviewDecision>,
    priority: Vec<String>,
}

impl Reply {
    fn empty(h: &Header) -> Self {
        Self {
            snapshot_id: h.snapshot_id.clone(),
            portfolio_id: h.portfolio_id.to_string(),
            target_session: h.target_session,
            watchlist: vec![],
            reviews: vec![],
            priority: vec![],
        }
    }
}

fn validate(ctx: &Context, pending: &[Pending], reply: &Reply) -> Result<()> {
    let selection: Selection = decode(json!({
        "snapshotId":reply.snapshot_id,"portfolioId":reply.portfolio_id,
        "targetSession":reply.target_session,"watchlist":reply.watchlist
    }))?;
    if validate_reply(ctx, &selection).is_err()
        || selection.watchlist.windows(2).any(|p| p[0].confidence < p[1].confidence)
    {
        return Err(Error("invalid nightly new-pick selection"));
    }
    let mut ids = BTreeSet::new();
    let mut priority = BTreeSet::new();
    if reply.reviews.len() != pending.len() {
        return Err(Error("nightly reply must review every pending setup exactly once"));
    }
    for review in &reply.reviews {
        let row = pending.iter().find(|p| p.watch_item_id == review.watch_item_id)
            .ok_or(Error("nightly review is outside the pending queue"))?;
        if row.ticker != review.ticker || !ids.insert(review.watch_item_id)
            || review.reason.trim().is_empty() || review.reason.encode_utf16().count() > 400
        {
            return Err(Error("invalid or duplicate nightly review"));
        }
        if !row.available(ctx.as_of_session) && review.decision != Decision::ReviewUnavailable {
            return Err(Error("missing pending evidence requires review_unavailable"));
        }
        if review.decision == Decision::Keep
            && row.completed_close.is_none_or(|close| close > row.max_entry)
        {
            return Err(Error("above-band pending setup cannot be kept"));
        }
        if review.decision == Decision::WaitForRetest
            && row.completed_close.is_none_or(|close| close <= row.max_entry)
        {
            return Err(Error("wait_for_retest requires a completed close above the entry ceiling"));
        }
        if review.decision.actionable() && row.completed_close.is_none_or(|close| close <= row.stop) {
            return Err(Error("pending setup at or below its stop cannot remain actionable"));
        }
        if review.decision.actionable() {
            priority.insert(row.ticker.as_str());
        }
    }
    for pick in &reply.watchlist {
        if pending.iter().any(|p| p.ticker == pick.ticker) || !priority.insert(&pick.ticker) {
            return Err(Error("pending tickers cannot receive new picks or entry zones"));
        }
    }
    let retired = reply.reviews.iter().filter(|r| r.decision == Decision::Retire).count();
    if pending.len() - retired + reply.watchlist.len() > ctx.max_selected {
        return Err(Error("nightly active queue exceeds maxSelected; only retirement frees capacity"));
    }
    if reply.priority.len() != priority.len()
        || reply.priority.iter().map(String::as_str).collect::<BTreeSet<_>>() != priority
    {
        return Err(Error("nightly priority must exactly rank actionable retained and new tickers"));
    }
    if reply.watchlist.iter().any(|pick| pick.replacement.is_some()
        && reply.priority.first() != Some(&pick.ticker))
    {
        return Err(Error("only global priority one may nominate a replacement"));
    }
    Ok(())
}

fn context(detail: &Value, h: &Header, names: &[String], count: usize) -> Result<(Context, Vec<Pending>)> {
    let actual = header(detail, h.portfolio_id, h.market, h.target_session)?;
    if actual.snapshot_id != h.snapshot_id || actual.session.open != h.session.open
        || actual.session.close != h.session.close
        || detail.get("currentWatchlist").is_some() || detail.get("acceptedPlan").is_some()
        || detail["maxSelected"].as_u64() != Some(30)
        || detail["maxOpenSwingPositions"].as_u64() != Some(3)
    {
        return Err(Error("nightly context does not match the review snapshot"));
    }
    let pending: Vec<Pending> = decode(detail["pending"].clone())?;
    if pending.len() != count || pending.len() > MAX_PENDING {
        return Err(Error("incomplete pending review evidence"));
    }
    let mut legacy = detail.clone();
    let obj = legacy.as_object_mut().ok_or(Error("invalid nightly context"))?;
    obj.remove("pending");
    obj.remove("targetSession");
    obj.insert("currentWatchlist".into(), json!({}));
    // Review snapshots use percentage paper fees, not the legacy fixed-per-share
    // execution field. validate_reply does not use it to size a new selection.
    obj.entry("costPerSharePerSide").or_insert(json!(0));
    obj.entry("maxPromptBytes").or_insert(json!(2_000_000));
    obj.entry("closedPositionContext").or_insert(Value::Null);
    let ctx: Context = decode(legacy)?;
    let mut ids = BTreeSet::new();
    let mut tickers = BTreeSet::new();
    for row in &pending {
        if row.watch_item_id.is_nil() || !ids.insert(row.watch_item_id)
            || !valid_ticker(&row.ticker) || !tickers.insert(&row.ticker)
            || row.rank == 0 || row.review_priority == Some(0)
            || row.stop <= Decimal::ZERO || row.stop >= row.trigger || row.trigger > row.max_entry
            || row.max_entry > Decimal::from(1_000_000_000) || row.max_quantity == 0
            || row.first_session > row.last_session
            || row.review_state.trim().is_empty() || row.review_state.len() > 60
            || row.completed_bar_session.is_some_and(|d| d > ctx.as_of_session)
            || row.completed_close.is_some_and(|c| c <= Decimal::ZERO)
            || row.daily_candles.len() > 60
            || row.daily_candles.windows(2).any(|p| p[0].0 >= p[1].0)
            || row.daily_candles.iter().any(|&(date, open, high, low, close, _)| {
                date > ctx.as_of_session || [open, high, low, close].iter().any(|v| *v <= Decimal::ZERO)
                    || low > open.min(close) || high < open.max(close)
            })
            || row.candidate.as_ref().is_some_and(|c| !c.is_object()
                || c.get("ticker").is_some_and(|ticker| ticker != &json!(row.ticker)))
            || ctx.positions.iter().any(|p| p.ticker == row.ticker)
        {
            return Err(Error("invalid or duplicate pending review evidence"));
        }
    }
    if !ctx.candidates.iter().map(|c| &c.ticker).eq(names.iter())
        || ctx.candidates.iter().any(|c| !c.stage2
            || c.technical_hit != Some(true) && c.fundamental_hit != Some(true)
            || tickers.contains(&c.ticker) || ctx.positions.iter().any(|p| p.ticker == c.ticker))
        || validate_reply(&ctx, &Selection {
            snapshot_id: h.snapshot_id.clone(), portfolio_id: h.portfolio_id.to_string(),
            target_session: h.target_session, watchlist: vec![],
        }).is_err()
    {
        return Err(Error("nightly finalists do not match complete scoped evidence"));
    }
    Ok((ctx, pending))
}

fn final_request(mut detail: Value, ctx: &Context, first_bound: u64, pending: usize) -> Result<(Request, usize)> {
    let rows = detail["candidates"].as_array().ok_or(Error("missing nightly candidates"))?.clone();
    let minimum = usize::from(pending == 0 && !rows.is_empty());
    // Only complete trailing NEW finalists may be removed. Pending rows and
    // every byte of their supplied evidence remain untouched, even at n == 0.
    for n in (minimum..=rows.len()).rev() {
        detail["candidates"] = json!(&rows[..n]);
        let input = detail.to_string();
        if input.len() + REVIEW.len() > ctx.max_prompt_bytes {
            continue;
        }
        if let Ok(request) = Request::new(REVIEW, &input, BUDGET.final_output)
            && first_bound + request.ceiling() <= BUDGET.hard
        {
            return Ok((request, n));
        }
    }
    Err(Error(if pending > 0 {
        "all pending review evidence cannot fit the reserved budget; no reviews submitted"
    } else {
        "no complete nightly finalist fits the reserved budget"
    }))
}

fn receipt(
    value: &Value, h: &Header, reply: &Reply,
    screened_count: usize, shortlisted: &[String], reviewed: &[String],
) -> Result<()> {
    let plan: Uuid = decode(value["planId"].clone())?;
    if value["status"] != "reviewed" || plan.is_nil()
        || value["portfolioId"] != json!(h.portfolio_id)
        || value["targetSession"] != json!(h.target_session)
        || !value["revision"].as_u64().is_some_and(|n| n > 0)
        || value["reviewedCount"].as_u64() != Some(reply.reviews.len() as u64)
        || value["priority"] != json!(reply.priority)
        || value.pointer("/telegram/sent").and_then(Value::as_bool).is_none()
    {
        return Err(Error("invalid nightly review receipt; do not rerun inference"));
    }
    if value["runSummary"] != json!({
        "screenedCount":screened_count,
        "shortlistedTickers":shortlisted,
        "selectedTickers":reply.watchlist.iter().map(|p| &p.ticker).collect::<Vec<_>>(),
    }) || value["reviewedTickers"] != json!(reviewed)
    {
        return Err(Error("nightly receipt run summary or reviewed tickers do not match submission; do not rerun inference"));
    }
    for (field, decision) in [
        ("added", None), ("retained", Some(Decision::Keep)),
        ("waiting", Some(Decision::WaitForRetest)), ("suspended", Some(Decision::Suspend)),
        ("retired", Some(Decision::Retire)), ("unavailable", Some(Decision::ReviewUnavailable)),
    ] {
        let expected: BTreeSet<&str> = match decision {
            None => reply.watchlist.iter().map(|p| p.ticker.as_str()).collect(),
            Some(d) => reply.reviews.iter().filter(|r| r.decision == d).map(|r| r.ticker.as_str()).collect(),
        };
        let actual: Vec<String> = decode(value[field].clone())?;
        if actual.len() != expected.len()
            || actual.iter().map(String::as_str).collect::<BTreeSet<_>>() != expected
        {
            return Err(Error("nightly receipt decisions do not match submission"));
        }
    }
    Ok(())
}

pub(super) async fn run<P: Borrow<Provider>>(
    api: &ApiClient, market: Market, configure: impl FnOnce() -> Result<P>,
) -> Result<Value> {
    let target = reconcile(api, None).await?.target_session;
    let screen = api.review_get().await?;
    if ["acceptedPlan", "preview", "acceptedPlanId", "testMaxMicroUsd"].iter().any(|key| screen.get(*key).is_some()) {
        return Err(Error("unexpected legacy plan or preview on nightly review screen"));
    }
    let h = header(&screen, api.portfolio(), market, target)?;
    let pending_count = screen["pendingCount"].as_u64().filter(|n| *n <= MAX_PENDING as u64)
        .ok_or(Error("invalid pending review count"))? as usize;
    let (universe, first) = screen_request(&screen, &h, BUDGET)?;
    let first_bound = first.as_ref().map(Request::ceiling).unwrap_or(0);
    let audit = api.watchlist_run.ok_or(Error("native watchlist invocation required"))?;
    let mut provider = None;
    if first.is_some() || pending_count > 0 {
        let minimum = Request::new(REVIEW, "", BUDGET.final_output)?.ceiling();
        if first_bound + minimum > BUDGET.hard {
            return Err(Error("complete screen leaves no nightly review budget"));
        }
        let configured = configure()?;
        let grant = api.review_post("watchlist-review/reserve",
            &json!({"snapshotId":h.snapshot_id,"targetSession":target})).await?;
        if grant["reserved"] != true || grant["snapshotId"] != h.snapshot_id
            || grant["portfolioId"] != json!(h.portfolio_id)
            || grant["targetSession"] != json!(target)
            || grant["maxMicroUsd"].as_u64() != Some(BUDGET.hard)
        {
            return Err(Error("invalid or ambiguous nightly budget reservation"));
        }
        provider = Some(configured);
    }
    let names = match first {
        Some(request) => rank_reply(&provider.as_ref().ok_or(Error("missing nightly reservation"))?
            .borrow().infer(audit, 1, request).await?, &universe)?,
        None => vec![],
    };
    let detail = api.review_post("watchlist-review/context",
        &json!({"snapshotId":h.snapshot_id,"tickers":names})).await?;
    let (mut ctx, pending) = context(&detail, &h, &names, pending_count)?;
    let mut reply = Reply::empty(&h);
    let mut reviewed = names.as_slice();
    if !names.is_empty() || !pending.is_empty() {
        let (request, count) = final_request(detail, &ctx, first_bound, pending.len())?;
        eprintln!("watchlist_review_budget run={audit} pending={} finalists_ranked={} finalists_reviewed={count} pass1_bound_micro_usd={first_bound} pass2_bound_micro_usd={} full_run_bound_micro_usd={} hard_micro_usd={HARD}",
            pending.len(), names.len(), request.ceiling(), first_bound + request.ceiling());
        reviewed = &names[..count];
        ctx.candidates.truncate(count);
        let text = provider.as_ref().ok_or(Error("missing nightly reservation"))?
            .borrow().infer(audit, 2, request).await?;
        reply = serde_json::from_str(&text).map_err(|_| Error("invalid nightly review JSON"))?;
    }
    validate(&ctx, &pending, &reply)?;
    let result = api.review_post("watchlist-review/submit",
        &json!({"snapshotId":h.snapshot_id,"tickers":reviewed,
            "shortlistedTickers":names,"selection":reply})).await?;
    receipt(&result, &h, &reply, universe.len(), &names, reviewed)?;
    // The atomic submit enqueues the summary. Never notify_watchlist_run again.
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::auth::mock::{self, Server};
    use std::sync::{Arc, Mutex, atomic::{AtomicUsize, Ordering}};

    const ID: Uuid = Uuid::from_u128(42);
    const RUN: Uuid = Uuid::from_u128(43);
    const DAY: &str = "2099-11-27";
    const PREV: &str = "2099-11-26";
    const SNAP: &str = "nightly-frozen-snapshot";

    fn screen(names: &[&str], pending: usize) -> Value {
        let rows: Vec<_> = names.iter().map(|name| {
            let mut row = json!({});
            for key in COLUMNS { row[key] = Value::Null; }
            row["ticker"] = json!(name);
            row["technicalHit"] = json!(true);
            row
        }).collect();
        json!({"schemaVersion":"marketedge.swing-shadow.v1","market":"india","portfolioId":ID,
            "snapshotId":SNAP,"targetSession":DAY,"prerequisitesReady":true,
            "session":{"date":DAY,"open":format!("{DAY}T03:45:00Z"),"close":format!("{DAY}T10:00:00Z")},
            "portfolioBrief":{"preferences":"Prefer tight bases.","currency":"INR","cash":100000,
                "openSwingPositions":1,"maxOpenSwingPositions":3},
            "eligibleCount":names.len(),"pendingCount":pending,"candidates":rows})
    }

    fn detail(names: &[&str], pending_count: usize) -> Value {
        let mut v: Value = serde_json::from_str(include_str!("../../examples/india-context.json")).unwrap();
        v["snapshotId"] = json!(SNAP);
        v["portfolioId"] = json!(ID);
        v["session"] = screen(&[], 0)["session"].clone();
        v["targetSession"] = json!(DAY);
        v["asOfSession"] = json!(PREV);
        v["maxSelected"] = json!(30);
        v["costPerSharePerSide"] = json!(0);
        v["maxPromptBytes"] = json!(500_000);
        v["closedPositionContext"] = json!([]);
        v.as_object_mut().unwrap().remove("currentWatchlist");
        let mut candidate = v["candidates"][0].clone();
        candidate["dailyCandles"] = json!([
            ["2099-11-20",90,95,89,94,3000],["2099-11-23",94,97,92,96,2800],
            ["2099-11-24",96,98,94,97,2600],["2099-11-25",94,98,93,97,2000],
            [PREV,97,100,96,99,2800]]);
        v["candidates"] = json!(names.iter().map(|name| {
            let mut c = candidate.clone();
            c["ticker"] = json!(name);
            c
        }).collect::<Vec<_>>());
        v["pending"] = json!((0..pending_count).map(|i| {
            let ticker = format!("OLD{i}");
            let current = json!({"stage2":true,"scannerMatches":[],"fundamental":null,
                "missingEvidence":[],"confirmedSwingLows":candidate["confirmedSwingLows"],
                "movingAverages":{"sma10":96,"sma20":95,"sma50":90,"sma200":80,
                    "ema10":97,"ema10AsOf":PREV,"closeVsEma10Pct":2.06}});
            json!({"watchItemId":Uuid::from_u128(100 + i as u128),"ticker":ticker,"rank":i+1,
                "reviewPriority":null,"trigger":100,"maxEntry":101,"stop":90,"maxQuantity":5,
                "firstSession":"2099-11-25","lastSession":"2099-12-01","reviewState":"active",
                "entryThesis":{"setup":"Original base under 100.","confirmation":"Completed reclaim into the original entry band.",
                    "invalidation":"Loss of the confirmed 90 low.","priorityRationale":"Tight structure compared with other original setups."},
                "evidenceAvailable":true,"completedBarSession":PREV,
                "completedClose":99,"dailyCandles":candidate["dailyCandles"],"candidate":current})
        }).collect::<Vec<_>>());
        v
    }

    fn reply(new_names: &[&str], pending_count: usize) -> Value {
        let sample: Value = serde_json::from_str(include_str!("../../examples/india-selection.json")).unwrap();
        let picks: Vec<_> = new_names.iter().map(|name| {
            let mut pick = sample["watchlist"][0].clone();
            pick["ticker"] = json!(name);
            pick
        }).collect();
        let old: Vec<_> = (0..pending_count).map(|i| format!("OLD{i}")).collect();
        json!({"snapshotId":SNAP,"portfolioId":ID,"targetSession":DAY,"watchlist":picks,
            "reviews":old.iter().enumerate().map(|(i,ticker)|json!({
                "watchItemId":Uuid::from_u128(100+i as u128),"ticker":ticker,"decision":"keep",
                "reason":"Completed close 99 remains below the unchanged ceiling 101."
            })).collect::<Vec<_>>(),
            "priority":old.into_iter().chain(new_names.iter().map(|s|s.to_string())).collect::<Vec<_>>()})
    }

    fn validate_value(detail: &Value, response: Value) -> Result<()> {
        let h = header(&screen(&["NEW"], detail["pending"].as_array().unwrap().len()),
            ID, Market::India, DAY.parse().unwrap())?;
        let names: Vec<_> = detail["candidates"].as_array().unwrap().iter()
            .map(|r| r["ticker"].as_str().unwrap().to_string()).collect();
        let (ctx, pending) = context(detail, &h, &names, detail["pending"].as_array().unwrap().len())?;
        validate(&ctx, &pending, &decode(response)?)
    }

    #[test]
    fn replies_require_every_exact_pending_identity_once_and_no_extra_fields() {
        let d = detail(&["NEW"], 2);
        let good = reply(&["NEW"], 2);
        assert!(validate_value(&d, good.clone()).is_ok());
        let mut cases = vec![];
        let mut v = good.clone(); v["reviews"].as_array_mut().unwrap().pop(); cases.push(v);
        let mut v = good.clone(); v["reviews"][1] = v["reviews"][0].clone(); cases.push(v);
        let mut v = good.clone(); v["reviews"][0]["watchItemId"] = json!(Uuid::from_u128(999)); cases.push(v);
        let mut v = good.clone(); v["reviews"][0]["ticker"] = json!("OLD1"); cases.push(v);
        let mut v = good.clone(); v["reviews"][0]["decision"] = json!("replace"); cases.push(v);
        let mut v = good.clone(); v["reviews"][0]["maxEntry"] = json!(999); cases.push(v);
        let mut v = good.clone(); v["reviews"][0]["reason"] = json!("😀".repeat(201)); cases.push(v);
        let mut v = good.clone(); v["reviews"][0]["reason"] = json!(" "); cases.push(v);
        let mut v = good.clone(); v["watchlist"][0]["ticker"] = json!("UNSCREENED"); cases.push(v);
        let mut v = good.clone(); v["watchlist"][0]["ticker"] = json!("OLD0"); cases.push(v);
        let mut v = good; v["resetExpiry"] = json!(true); cases.push(v);
        for value in cases { assert!(validate_value(&d, value).is_err()); }
    }

    #[test]
    fn missing_evidence_never_means_keep_wait_suspend_or_retire() {
        for missing in ["flag", "close", "date", "bars", "short_history", "thesis", "stale"] {
            let mut d = detail(&[], 1);
            match missing {
                "flag" => d["pending"][0]["evidenceAvailable"] = json!(false),
                "close" => d["pending"][0]["completedClose"] = Value::Null,
                "date" => d["pending"][0]["completedBarSession"] = Value::Null,
                "bars" => d["pending"][0]["dailyCandles"] = json!([]),
                "short_history" => { d["pending"][0]["dailyCandles"].as_array_mut().unwrap().remove(0); },
                "thesis" => d["pending"][0]["entryThesis"] = Value::Null,
                "stale" => d["pending"][0]["completedBarSession"] = json!("2099-11-25"),
                _ => unreachable!(),
            }
            for decision in ["keep", "wait_for_retest", "suspend", "retire", "review_unavailable"] {
                let mut v = reply(&[], 1);
                v["reviews"][0]["decision"] = json!(decision);
                if !matches!(decision, "keep" | "wait_for_retest") { v["priority"] = json!([]); }
                assert_eq!(validate_value(&d, v).is_ok(), decision == "review_unavailable", "{missing}: {decision}");
            }
        }
    }

    #[test]
    fn above_band_keep_is_rejected_but_original_band_can_wait_suspend_or_retire() {
        let mut d = detail(&[], 1);
        d["pending"][0]["completedClose"] = json!(102);
        d["pending"][0]["dailyCandles"][4] = json!([PREV,99,103,98,102,2800]);
        for decision in ["keep", "wait_for_retest", "suspend", "retire"] {
            let mut v = reply(&[], 1);
            v["reviews"][0]["decision"] = json!(decision);
            if matches!(decision, "suspend" | "retire") { v["priority"] = json!([]); }
            assert_eq!(validate_value(&d, v).is_ok(), decision != "keep");
        }
        d["pending"][0]["completedClose"] = json!(101);
        d["pending"][0]["dailyCandles"][4][4] = json!(101);
        assert!(validate_value(&d, reply(&[], 1)).is_ok());
    }

    #[test]
    fn priority_is_exactly_the_global_actionable_union() {
        let mut d = detail(&["NEW"], 5);
        d["pending"][1]["completedClose"] = json!(102);
        d["pending"][1]["dailyCandles"][4] = json!([PREV,99,103,98,102,2800]);
        let mut good = reply(&["NEW"], 5);
        for (i, decision) in ["keep", "wait_for_retest", "suspend", "retire", "review_unavailable"].iter().enumerate() {
            good["reviews"][i]["decision"] = json!(decision);
        }

        good["priority"] = json!(["NEW", "OLD1", "OLD0"]);
        assert!(validate_value(&d, good.clone()).is_ok());
        for invalid in [json!([]), json!(["NEW","OLD0"]), json!(["NEW","OLD1","OLD0","OLD2"]),
            json!(["NEW","OLD1","OLD1"]), json!(["NEW","OLD1","UNLISTED"])] {
            let mut v = good.clone(); v["priority"] = invalid;
            assert!(validate_value(&d, v).is_err());
        }
    }

    #[test]
    fn pending_supplemental_evidence_may_be_compact_or_null_without_duplicate_candles() {
        let mut d = detail(&[], 1);
        for supplemental in [
            json!({"stage2":true,"scannerMatches":[],"fundamental":null,"missingEvidence":[],
                "confirmedSwingLows":{"original-low":90},"movingAverages":{"sma10":98,"ema10":97}}),
            Value::Null,
        ] {
            d["pending"][0]["candidate"] = supplemental;
            assert!(validate_value(&d, reply(&[], 1)).is_ok());
        }
    }

    #[test]
    fn wait_requires_an_above_ceiling_close_and_actionable_reviews_require_an_unbroken_stop() {
        let mut d = detail(&[], 1);
        let mut waiting = reply(&[], 1);
        waiting["reviews"][0]["decision"] = json!("wait_for_retest");
        assert!(validate_value(&d, waiting).is_err());
        for close in [90, 89] {
            d["pending"][0]["completedClose"] = json!(close);
            d["pending"][0]["dailyCandles"][4] = json!([PREV,close,100,88,close,2800]);
            assert!(validate_value(&d, reply(&[], 1)).is_err());
        }
    }

    #[test]
    fn only_retirement_frees_total_queue_capacity_for_new_picks() {
        let d = detail(&["NEW"], 30);
        assert!(validate_value(&d, reply(&[], 30)).is_ok());
        for decision in ["keep", "wait_for_retest", "suspend", "review_unavailable", "retire"] {
            let mut v = reply(&["NEW"], 30);
            v["reviews"][0]["decision"] = json!(decision);
            if !matches!(decision, "keep" | "wait_for_retest") {
                v["priority"].as_array_mut().unwrap().remove(0);
            }
            assert_eq!(validate_value(&d, v).is_ok(), decision == "retire", "{decision}");
        }
    }

    #[test]
    fn legacy_new_pick_validation_and_context_fences_are_preserved() {
        let d = detail(&["NEW"], 1);
        let good = reply(&["NEW"], 1);
        for field in ["snapshotId", "portfolioId", "targetSession"] {
            let mut v = good.clone();
            v[field] = json!(if field == "targetSession" { "2099-11-28" } else { "wrong" });
            assert!(validate_value(&d, v).is_err());
        }
        for (field, invalid) in [("stopEvidenceId", json!("invented")), ("maxQuantity", json!(0)),
            ("trigger", json!(1)), ("entryThesis", Value::Null)] {
            let mut v = good.clone(); v["watchlist"][0][field] = invalid;
            assert!(validate_value(&d, v).is_err());
        }
        for field in ["snapshotId", "currentWatchlist", "maxOpenSwingPositions", "pending"] {
            let mut invalid = d.clone();
            invalid[field] = match field {
                "currentWatchlist" => json!({}), "maxOpenSwingPositions" => json!(4),
                "pending" => json!([d["pending"][0], d["pending"][0]]), _ => json!("wrong"),
            };
            assert!(validate_value(&invalid, good.clone()).is_err());
        }
        let mut contracted = d;
        for field in ["costPerSharePerSide", "maxPromptBytes", "closedPositionContext"] {
            contracted.as_object_mut().unwrap().remove(field);
        }
        assert!(validate_value(&contracted, good).is_ok());
    }

    fn envelope(reply: Value) -> Value {
        json!({"model":provider::MODEL,"status":"completed","usage":{"input_tokens":78,"output_tokens":43},
            "output":[{"type":"message","role":"assistant","status":"completed",
                "content":[{"type":"output_text","text":reply.to_string()}]}]})
    }

    struct Fixture {
        api: ApiClient,
        http: Server,
        foundry: Server,
        calls: Arc<AtomicUsize>,
        submitted: Arc<Mutex<Option<Value>>>,
    }

    impl Fixture {
        async fn new(s: Value, d: Value, first: Value, second: Value, fail: &'static str) -> Self {
            let submitted = Arc::new(Mutex::new(None));
            let saved = submitted.clone();
            let shortlisted = first.get("finalists").cloned().unwrap_or(json!([]));
            let http = mock::server(move |req| {
                assert!(req.headers.to_ascii_lowercase().contains(&format!(
                    "x-marketedge-watchlist-run: {RUN}")));
                let path = req.line.split_ascii_whitespace().nth(1).unwrap()
                    .split_once("/agent/").unwrap().1;
                let body: Value = serde_json::from_str(&req.body).unwrap_or(Value::Null);
                if path == fail { return (409, String::new(), "private server detail".into()); }
                let result = match path {
                    "watchlist/reconcile" => json!({"targetSession":DAY,"revision":2,"expired":0,"invalidated":0}),
                    "watchlist-review/screen" => s.clone(),
                    "watchlist-review/reserve" => {
                        assert_eq!(body, json!({"snapshotId":SNAP,"targetSession":DAY}));
                        json!({"portfolioId":ID,"targetSession":DAY,"snapshotId":SNAP,
                            "maxMicroUsd":if fail == "grant" { 200000 } else { HARD },"reserved":true})
                    },
                    "watchlist-review/context" => {
                        assert_eq!(body["snapshotId"], SNAP);
                        assert_eq!(body["tickers"], json!(d["candidates"].as_array().unwrap().iter()
                            .map(|r|r["ticker"].as_str().unwrap()).collect::<Vec<_>>()));
                        d.clone()
                    },
                    "watchlist-review/submit" => {
                        assert_eq!(body["shortlistedTickers"], shortlisted);
                        *saved.lock().unwrap() = Some(body.clone());
                        let reply: Reply = decode(body["selection"].clone()).unwrap();
                        let mut result = json!({"status":"reviewed","planId":Uuid::from_u128(32),
                            "portfolioId":ID,"targetSession":DAY,"revision":3,"reviewedCount":reply.reviews.len(),
                            "priority":reply.priority,"added":reply.watchlist.iter().map(|p|&p.ticker).collect::<Vec<_>>(),
                            "runSummary":{"screenedCount":s["eligibleCount"],
                                "shortlistedTickers":body["shortlistedTickers"],
                                "selectedTickers":reply.watchlist.iter().map(|p|&p.ticker).collect::<Vec<_>>()},
                            "reviewedTickers":body["tickers"],
                            "telegram":{"sent":fail != "delivery"}});
                        for (field, decision) in [
                            ("retained", Decision::Keep), ("waiting", Decision::WaitForRetest),
                            ("suspended", Decision::Suspend), ("retired", Decision::Retire),
                            ("unavailable", Decision::ReviewUnavailable),
                        ] {
                            result[field] = json!(reply.reviews.iter().filter(|r|r.decision == decision)
                                .map(|r|&r.ticker).collect::<Vec<_>>());
                        }
                        match fail {
                            "missing-summary" => { result.as_object_mut().unwrap().remove("runSummary"); },
                            "null-summary" => result["runSummary"] = Value::Null,
                            "screened-count" => result["runSummary"]["screenedCount"] = json!(999),
                            "missing-count" => { result["runSummary"].as_object_mut().unwrap().remove("screenedCount"); },
                            "shortlist" => result["runSummary"]["shortlistedTickers"] = json!([]),
                            "missing-shortlist" => { result["runSummary"].as_object_mut().unwrap().remove("shortlistedTickers"); },
                            "shortlist-reviewed" => result["runSummary"]["shortlistedTickers"] = body["tickers"].clone(),
                            "shortlist-order" => result["runSummary"]["shortlistedTickers"].as_array_mut().unwrap().reverse(),
                            "selected" => result["runSummary"]["selectedTickers"] = json!(reply.priority),
                            "selected-order" => result["runSummary"]["selectedTickers"].as_array_mut().unwrap().reverse(),
                            "missing-selected" => { result["runSummary"].as_object_mut().unwrap().remove("selectedTickers"); },
                            "missing-reviewed" => { result.as_object_mut().unwrap().remove("reviewedTickers"); },
                            "null-reviewed" => result["reviewedTickers"] = Value::Null,
                            "reviewed" => result["reviewedTickers"] = json!([]),
                            "reviewed-order" => result["reviewedTickers"].as_array_mut().unwrap().reverse(),
                            _ => {},
                        }
                        result
                    },
                    _ => panic!("unexpected legacy route: {path}"),
                };
                (200, String::new(), result.to_string())
            }).await;
            let calls = Arc::new(AtomicUsize::new(0));
            let counted = calls.clone();
            let foundry = mock::server(move |req| {
                let wire: Value = serde_json::from_str(&req.body).unwrap();
                let i = counted.fetch_add(1, Ordering::SeqCst);
                assert!(i < 2, "no paid retries");
                assert!(!req.body.contains("runSummary"));
                assert!(!req.body.contains("shortlistedTickers"));
                if fail == "inference" { return (503, String::new(), String::new()); }
                let is_screen = wire["text"].is_object();
                (200, String::new(), envelope(if is_screen { first.clone() } else { second.clone() }).to_string())
            }).await;
            let mut api = ApiClient::mock(http.base.clone(), ID, Access::Plan);
            api.watchlist_run = Some(RUN);
            Self { api, http, foundry, calls, submitted }
        }

        async fn run(&self) -> Result<Value> {
            let p = Provider::mock(self.foundry.base.join("/openai/v1/responses").unwrap());
            run(&self.api, Market::India, || Ok(p)).await
        }
    }

    #[tokio::test]
    async fn review_and_new_picks_share_one_reservation_two_calls_and_atomic_summary() {
        let f = Fixture::new(screen(&["NEW"], 2), detail(&["NEW"], 2),
            json!({"finalists":["NEW"]}), reply(&["NEW"], 2), "").await;
        let result = f.run().await.unwrap();
        assert_eq!(result["status"], "reviewed");
        assert_eq!(result["reviewedCount"], 2);
        assert_eq!(result["runSummary"], json!({
            "screenedCount":1,"shortlistedTickers":["NEW"],"selectedTickers":["NEW"]}));
        assert_eq!(result["reviewedTickers"], json!(["NEW"]));
        assert_eq!(f.calls.load(Ordering::SeqCst), 2);
        assert_eq!(f.submitted.lock().unwrap().as_ref().unwrap()["tickers"], json!(["NEW"]));
        assert_eq!(f.http.received.lock().unwrap().iter().filter(|r|r.line.contains("/reserve ")).count(), 1);
        assert!(!f.http.received.lock().unwrap().iter().any(|r|r.line.contains("telegram/")));
        let requests = f.http.received.lock().unwrap();
        let agent: Vec<_> = requests.iter().filter(|r|r.line.contains("/agent/")).collect();
        assert!(agent[0].line.contains("/watchlist/reconcile "));
        assert!(agent[1].line.contains("/watchlist-review/screen "));
        assert_eq!(agent.iter().filter(|r|r.line.contains("/watchlist/reconcile ")).count(), 1);
    }

    #[tokio::test]
    async fn empty_first_ranking_or_empty_new_universe_still_reviews_every_pending_row() {
        for has_screen in [true, false] {
            let s = screen(if has_screen { &["NEW"] } else { &[] }, 2);
            let f = Fixture::new(s, detail(&[], 2), json!({"finalists":[]}), reply(&[], 2), "").await;
            let result = f.run().await.unwrap();
            assert_eq!(result["reviewedCount"], 2);
            assert_eq!(result["runSummary"], json!({
                "screenedCount":usize::from(has_screen),"shortlistedTickers":[],"selectedTickers":[]}));
            assert_eq!(result["reviewedTickers"], json!([]));
            assert_eq!(f.calls.load(Ordering::SeqCst), if has_screen { 2 } else { 1 });
            assert!(f.http.received.lock().unwrap().iter().any(|r|r.line.contains("/reserve ")));
            assert_eq!(f.submitted.lock().unwrap().as_ref().unwrap()["selection"]["reviews"].as_array().unwrap().len(), 2);
        }
    }

    #[tokio::test]
    async fn genuinely_empty_run_persists_without_reservation_provider_or_notification() {
        let f = Fixture::new(screen(&[], 0), detail(&[], 0), Value::Null, Value::Null, "").await;
        let result = run(&f.api, Market::India, || -> Result<Provider> { panic!("no provider needed") }).await.unwrap();
        assert_eq!(result["added"], json!([]));
        assert_eq!(result["runSummary"], json!({
            "screenedCount":0,"shortlistedTickers":[],"selectedTickers":[]}));
        assert_eq!(result["reviewedTickers"], json!([]));
        assert_eq!(f.calls.load(Ordering::SeqCst), 0);
        assert!(f.submitted.lock().unwrap().is_some());
        assert!(!f.http.received.lock().unwrap().iter().any(|r|r.line.contains("/reserve ")));
    }

    #[tokio::test]
    async fn missing_reviews_reservation_failure_and_inference_failure_never_submit_or_retry() {
        for fail in ["missing", "watchlist-review/reserve", "grant", "inference"] {
            let f = Fixture::new(screen(&["NEW"], 1), detail(&[], 1),
                json!({"finalists":[]}), reply(&[], 0), fail).await;
            assert!(f.run().await.is_err(), "{fail}");
            assert!(f.submitted.lock().unwrap().is_none());
            assert!(f.calls.load(Ordering::SeqCst) <= if fail == "missing" { 2 } else { 1 });
        }
    }

    #[tokio::test]
    async fn failed_api_delivery_is_returned_unchanged_for_the_native_delivery_check() {
        let f = Fixture::new(screen(&[], 1), detail(&[], 1),
            Value::Null, reply(&[], 1), "delivery").await;
        assert_eq!(f.run().await.unwrap()["telegram"]["sent"], false);
        assert_eq!(f.calls.load(Ordering::SeqCst), 1);
    }

    #[tokio::test]
    async fn new_submissions_require_exact_complete_summary_and_reviewed_receipts_without_retries() {
        for fail in [
            "missing-summary", "null-summary", "screened-count", "missing-count",
            "shortlist", "missing-shortlist", "shortlist-order", "selected", "selected-order", "missing-selected",
            "missing-reviewed", "null-reviewed", "reviewed", "reviewed-order",
        ] {
            let f = Fixture::new(screen(&["NEW", "SECOND", "OTHER"], 1), detail(&["NEW", "SECOND"], 1),
                json!({"finalists":["NEW","SECOND"]}), reply(&["NEW", "SECOND"], 1), fail).await;
            let error = f.run().await.err().unwrap_or_else(|| panic!("accepted {fail}")).to_string();
            assert!(error.contains("run summary or reviewed tickers"), "{fail}: {error}");
            assert!(error.contains("do not rerun inference"), "{fail}: {error}");
            assert_eq!(f.calls.load(Ordering::SeqCst), 2);
            assert_eq!(f.http.received.lock().unwrap().iter().filter(|r|r.line.contains("/submit ")).count(), 1);
        }
    }

    #[tokio::test]
    async fn full_ranked_ten_survive_one_reviewed_and_zero_selected_without_retained_priority() {
        let names: Vec<_> = (0..10).map(|i| format!("NEW{i}")).collect();
        let names: Vec<_> = names.iter().map(String::as_str).collect();
        let mut d = detail(&names, 1);
        d["candidates"][1]["stockAi"] = json!(" complete evidence".repeat(80_000));
        let mut universe = names.clone();
        universe.extend(["OTHER", "ANOTHER"]);
        let f = Fixture::new(screen(&universe, 1), d, json!({"finalists":names}), reply(&[], 1), "").await;
        let result = f.run().await.unwrap();
        assert_eq!(result["runSummary"], json!({
            "screenedCount":12,"shortlistedTickers":names,"selectedTickers":[]}));
        assert_eq!(result["reviewedTickers"], json!(["NEW0"]));
        assert_eq!(result["priority"], json!(["OLD0"]));
        assert_eq!(result["added"], json!([]));
        let submitted = f.submitted.lock().unwrap();
        let submitted = submitted.as_ref().unwrap();
        assert_eq!(submitted["shortlistedTickers"], json!(names));
        assert_eq!(submitted["tickers"], json!(["NEW0"]));
        assert_eq!(f.calls.load(Ordering::SeqCst), 2);
        assert_eq!(f.http.received.lock().unwrap().iter().filter(|r|r.line.contains("/reserve ")).count(), 1);
    }

    #[tokio::test]
    async fn shortlist_remains_required_when_budget_leaves_only_pending_reviews() {
        for fail in ["", "shortlist-reviewed"] {
            let mut d = detail(&["NEW"], 1);
            d["candidates"][0]["stockAi"] = json!(" complete evidence".repeat(80_000));
            let f = Fixture::new(screen(&["NEW", "OTHER"], 1), d,
                json!({"finalists":["NEW"]}), reply(&[], 1), fail).await;
            let result = f.run().await;
            assert_eq!(result.is_ok(), fail.is_empty(), "{fail}");
            let submitted = f.submitted.lock().unwrap();
            let submitted = submitted.as_ref().unwrap();
            assert_eq!(submitted["shortlistedTickers"], json!(["NEW"]));
            assert_eq!(submitted["tickers"], json!([]));
            assert_eq!(f.calls.load(Ordering::SeqCst), 2);
            if let Ok(result) = result {
                assert_eq!(result["runSummary"], json!({
                    "screenedCount":2,"shortlistedTickers":["NEW"],"selectedTickers":[]}));
                assert_eq!(result["reviewedTickers"], json!([]));
            }
        }
    }

    #[tokio::test]
    async fn all_thirty_pending_and_their_evidence_survive_prefix_budget_trimming() {
        let mut d = detail(&["NEW", "TRAILING"], 30);
        for row in d["pending"].as_array_mut().unwrap() {
            row["dailyCandles"] = json!((0..20).map(|i| {
                let date = PREV.parse::<NaiveDate>().unwrap() - chrono::TimeDelta::days(19-i);
                json!([date,97,100,96,99,2800])
            }).collect::<Vec<_>>());
        }
        d["candidates"][1]["stockAi"] = json!(" complete evidence".repeat(80_000));
        let original_pending = d["pending"].clone();
        let mut names = vec!["NEW".to_string(), "TRAILING".to_string()];
        names.extend((0..235).map(|i| format!("CANDIDATE{i}")));
        let names: Vec<_> = names.iter().map(String::as_str).collect();
        let mut s = screen(&names, 30);
        for row in s["candidates"].as_array_mut().unwrap() {
            for key in ["rs", "rsRank", "weeksInStage2", "ema10ExtensionPct", "pivotDistancePct",
                "stopDistancePct", "rangeContraction", "relVolume"] {
                row[key] = json!(2.1234);
            }
            row["quadrant"] = json!("leading");
            row["adClassification"] = json!("accumulating");
            row["adRatio"] = json!(0.72);
            row["stage2Class"] = json!("continuing");
            row["completedBarSession"] = json!(PREV);
        }
        let h = header(&s, ID, Market::India, DAY.parse().unwrap()).unwrap();
        let (_, first) = screen_request(&s, &h, BUDGET).unwrap();
        let first_bound = first.unwrap().ceiling();
        let (ctx, _) = context(&d, &h, &["NEW".into(), "TRAILING".into()], 30).unwrap();
        let mut complete = d.clone();
        complete["candidates"] = json!([complete["candidates"][0]]);
        let complete_bound = Request::new(REVIEW, &complete.to_string(), BUDGET.final_output).unwrap().ceiling();
        let (request, count) = final_request(d, &ctx, first_bound, 30)
            .unwrap_or_else(|error| panic!("{error}: screen={first_bound}, complete_final={complete_bound}, hard={HARD}"));
        assert_eq!(count, 1);
        assert!(first_bound + request.ceiling() <= HARD);
        let foundry = mock::server(move |req| {
            let wire: Value = serde_json::from_str(&req.body).unwrap();
            let input: Value = serde_json::from_str(wire["input"].as_str().unwrap()).unwrap();
            assert_eq!(input["pending"], original_pending);
            assert_eq!(input["candidates"].as_array().unwrap().len(), 1);
            assert_eq!(wire["max_output_tokens"], BUDGET.final_output);
            (200, String::new(), envelope(reply(&["NEW"], 30)).to_string())
        }).await;
        Provider::mock(foundry.base.join("/openai/v1/responses").unwrap())
            .infer(RUN, 2, request).await.unwrap();
    }

    #[tokio::test]
    async fn dropping_all_new_finalists_never_drops_pending_but_oversized_pending_fails_explicitly() {
        let mut d = detail(&["NEW"], 1);
        d["candidates"][0]["stockAi"] = json!(" complete evidence".repeat(80_000));
        let s = screen(&["NEW"], 1);
        let h = header(&s, ID, Market::India, DAY.parse().unwrap()).unwrap();
        let (ctx, _) = context(&d, &h, &["NEW".into()], 1).unwrap();
        assert_eq!(final_request(d, &ctx, 25000, 1).unwrap().1, 0);

        let mut huge = detail(&[], 1);
        huge["pending"][0]["candidate"]["stockAi"] = json!(" complete evidence".repeat(80_000));
        let f = Fixture::new(screen(&[], 1), huge, Value::Null, Value::Null, "").await;
        let error = f.run().await.err().unwrap().to_string();
        assert!(error.contains("all pending review evidence cannot fit"));
        assert_eq!(f.calls.load(Ordering::SeqCst), 0);
        assert!(f.submitted.lock().unwrap().is_none());
    }

    #[tokio::test]
    async fn review_routes_require_plan_access_a_native_invocation_and_an_exact_allowlist() {
        let http = mock::server(|_| panic!("invalid review authorization must not access the network")).await;
        let mut api = ApiClient::mock(http.base.clone(), ID, Access::Plan);
        assert!(api.review_get().await.is_err());
        api.watchlist_run = Some(Uuid::nil());
        assert!(api.review_get().await.is_err());
        api.watchlist_run = Some(RUN);
        api.guard_job(Some(Uuid::from_u128(44)));
        assert!(api.review_get().await.is_err());
        api.guard_job(None);
        assert!(api.review_post("finalists/submit", &json!({})).await.is_err());
        let mut executor = ApiClient::mock(http.base.clone(), ID, Access::Execute);
        executor.watchlist_run = Some(RUN);
        assert!(executor.review_get().await.is_err());
        assert!(http.received.lock().unwrap().is_empty());
    }
}
