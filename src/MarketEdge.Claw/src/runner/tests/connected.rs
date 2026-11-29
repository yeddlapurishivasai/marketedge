use super::*;
use marketedge_swing_shadow::providers::{FeedError, FeedFailure};

const END: &str = "2026-11-27T04:15:00Z";

#[tokio::test]
async fn after_hours_ready_watchlist_and_pending_close_make_no_trading_writes() {
    let id = Uuid::from_u128(123);
    // Sunday with a ready Monday watchlist, an open holding, a queued close, and Risk Off.
    let mut payload = state(id, false);
    payload["watchlist"][0]["targetSession"] = json!("2026-11-30");
    payload["watchlist"][0]["firstSession"] = json!("2026-11-30");
    payload["regime"] = json!("risk_off");
    let mock = mock::server(move |req| {
        assert_eq!(
            req.line,
            format!("GET /api/portfolios/{id}/agent/state HTTP/1.1")
        );
        (200, String::new(), payload.to_string())
    })
    .await;
    let api = ApiClient::mock(mock.base.clone(), id, Access::Execute);
    let feed = FixtureFeed::new(Err(FeedFailure::Unavailable));
    for mode in [
        Invocation::Manual {},
        Invocation::Scheduled {
            expected_session: "2026-11-27".parse().unwrap(),
            expected_slot: Slot::Afternoon,
        },
    ] {
        let result = run_once(&api, &feed, mode, || time("2026-11-29T14:07:19Z"))
            .await
            .unwrap();
        assert_eq!(result["status"], "market_closed");
        assert_eq!(
            result["message"],
            "Outside market hours. I cannot update this paper portfolio. No trades were opened or closed."
        );
        assert_eq!(result["tradingWrites"], 0);
        assert_eq!(result["actions"], json!([]));
        assert!(result.get("runId").is_none());
    }
    assert_eq!(feed.calls.get(), 0);
    assert_eq!(mock.received.lock().unwrap().len(), 3); // one auth request and two state reads
}

#[tokio::test]
async fn after_hours_unverified_state_is_not_a_market_closed_result() {
    let id = Uuid::from_u128(123);
    for case in [
        "forbidden",
        "missing_session",
        "invalid_bounds",
        "wrong_portfolio",
        "archived",
    ] {
        let mut payload = state(id, true);
        match case {
            "missing_session" => {
                payload.as_object_mut().unwrap().remove("session");
            }
            "invalid_bounds" => payload["session"]["close"] = payload["session"]["open"].clone(),
            "wrong_portfolio" => payload["portfolio"]["id"] = json!(Uuid::from_u128(456)),
            "archived" => payload["portfolio"]["archived"] = json!(true),
            _ => {}
        }
        let mock = mock::server(move |req| {
            assert_eq!(
                req.line,
                format!("GET /api/portfolios/{id}/agent/state HTTP/1.1")
            );
            (
                if case == "forbidden" { 403 } else { 200 },
                String::new(),
                payload.to_string(),
            )
        })
        .await;
        let api = ApiClient::mock(mock.base.clone(), id, Access::Execute);
        let feed = FixtureFeed::new(Err(FeedFailure::Unavailable));
        assert!(
            run_once(&api, &feed, Invocation::Manual {}, || time(
                "2026-11-29T14:07:19Z"
            ))
            .await
            .is_err(),
            "{case}"
        );
        assert_eq!(feed.calls.get(), 0);
        assert_eq!(mock.received.lock().unwrap().len(), 2);
    }
}

fn clock() -> DateTime<Utc> {
    time("2026-11-27T04:16:00Z")
}

fn candle(ticker: &str, price: u32) -> Value {
    json!({"ticker":ticker,"price":price,"source":"zerodha","observedAt":END})
}

fn relogin() -> (u16, String, String) {
    (
        409,
        String::new(),
        json!({"title":"relogin-required","detail":"private upstream error"}).to_string(),
    )
}

fn get_candle(id: Uuid, ticker: &str) -> String {
    format!(
        "GET /api/portfolios/{id}/agent/kite-candle?ticker={ticker}&windowEnd=2026-11-27T04%3A15%3A00Z HTTP/1.1"
    )
}

struct FixtureFeed {
    yahoo: Result<Decimal, FeedFailure>,
    calls: Cell<usize>,
    offset: TimeDelta,
}

impl FixtureFeed {
    fn new(yahoo: Result<Decimal, FeedFailure>) -> Self {
        Self {
            yahoo,
            calls: Cell::new(0),
            offset: TimeDelta::zero(),
        }
    }
}

impl QuoteFeed for FixtureFeed {
    async fn latest(
        &self,
        api: &ApiClient,
        market: Market,
        ticker: &str,
        now: DateTime<Utc>,
        window: DateTime<Utc>,
    ) -> Result<Option<Observation>, ApiError> {
        feed::route(api, market, ticker, window, async {
            self.calls.set(self.calls.get() + 1);
            self.yahoo
                .map(|price| Observation {
                    observed_at: window + self.offset,
                    price,
                    source: PriceSource::Yahoo,
                    fetched_at: now,
                    basis: PriceBasis::Unadjusted,
                    quality: FeedQuality::DelayUnknown,
                    interval_seconds: 300,
                    completed: true,
                    fallback_reason: None,
                })
                .map_err(|failure| FeedError {
                    source: Some(PriceSource::Yahoo),
                    failure,
                    fallback_reason: None,
                })
        })
        .await
    }
}

#[tokio::test]
async fn action_discards_partial_scan_rechecks_new_session_then_replays_without_candles() {
    let id = Uuid::from_u128(123);
    let mut scans = 0;
    let mut committed = Value::Null;
    let mock = mock::server(move |req| {
        let path = format!("/api/portfolios/{id}/agent");
        if req.line == format!("GET {path}/state HTTP/1.1") {
            let mut payload = state(id, true);
            payload["currentRun"] = committed.clone();
            return (200, String::new(), payload.to_string());
        }
        if req.line == get_candle(id, "HOLDING") {
            scans += 1;
            return (200, String::new(), candle("HOLDING", scans).to_string());
        }
        if req.line == get_candle(id, "WATCH") {
            return if scans == 1 { relogin() } else { (200, String::new(), candle("WATCH", 12).to_string()) };
        }
        assert_eq!(req.line, format!("POST {path}/tick HTTP/1.1"));
        let tick: Value = serde_json::from_str(&req.body).unwrap();
        assert_eq!(tick["observations"], json!([candle("HOLDING", 2), candle("WATCH", 12)]));
        let receipt = json!({"status":"processed","revision":9,"runId":tick["requestId"],"session":"2026-11-27",
            "windowStart":END,"slot":tick["slot"],"actions":[]});
        committed = receipt.clone();
        committed["status"] = json!("already_processed");
        (200, String::new(), receipt.to_string())
    }).await;
    let api = ApiClient::mock(mock.base.clone(), id, Access::Execute);
    let feed = FixtureFeed::new(Err(FeedFailure::Unavailable));
    assert_eq!(
        run_once(&api, &feed, Invocation::Manual {}, clock)
            .await
            .unwrap_err(),
        "yahoo-fallback-unavailable"
    );
    assert!(
        !mock
            .received
            .lock()
            .unwrap()
            .iter()
            .any(|req| req.line.contains("/tick "))
    );

    // Same runner and Entra client, but now the API has a new broker session.
    let success = run_once(&api, &feed, Invocation::Manual {}, clock)
        .await
        .unwrap();
    let before_replay = mock.received.lock().unwrap().len();
    let replay = run_once(&api, &feed, Invocation::Manual {}, clock)
        .await
        .unwrap();
    assert_eq!(replay["status"], "already_processed");
    assert_eq!(replay["runId"], success["runId"]);
    assert_eq!(feed.calls.get(), 1);
    let log = mock.received.lock().unwrap();
    assert_eq!(log.len(), before_replay + 1);
    assert!(log.last().unwrap().line.contains("/state "));
    assert_eq!(
        log.iter()
            .filter(|req| req.line.contains("kite-candle?"))
            .count(),
        4
    );
    assert_eq!(
        log.iter().filter(|req| req.line.contains("/tick ")).count(),
        1
    );
}

#[tokio::test]
async fn both_monitors_surface_unavailable_fallback_and_do_not_commit_the_slot() {
    let id = Uuid::from_u128(123);
    let mock = mock::server(move |req| {
        if req.line.ends_with("/agent/state HTTP/1.1") {
            (200, String::new(), state(id, true).to_string())
        } else {
            assert_eq!(req.line, get_candle(id, "HOLDING"));
            relogin()
        }
    })
    .await;
    let feed = FixtureFeed::new(Err(FeedFailure::NotConfigured));
    for (mode, access) in [
        (Mode::Observe, Access::Observe),
        (Mode::Execute, Access::Execute),
    ] {
        let api = ApiClient::mock(mock.base.clone(), id, access);
        let mut progress = Progress::default();
        assert_eq!(
            poll(&api, &feed, &mut progress, mode, clock)
                .await
                .unwrap_err()
                .to_string(),
            "yahoo-fallback-unavailable"
        );
        assert!(progress.completed.is_empty());
    }
    assert_eq!(mock.received.lock().unwrap().len(), 6);
}

#[tokio::test]
async fn entry_check_uses_yahoo_for_provider_failures_but_not_for_api_access_denials() {
    let id = Uuid::from_u128(123);
    let mut responses = [
        relogin(),
        (204, String::new(), String::new()),
        (403, String::new(), "private upstream error".into()),
        (
            403,
            String::new(),
            json!({"title":"quote-permission-denied","detail":"private upstream error"})
                .to_string(),
        ),
        (
            503,
            String::new(),
            json!({"title":"provider-unavailable","detail":"private upstream error"}).to_string(),
        ),
        (200, String::new(), candle("WATCH", 13).to_string()),
    ]
    .into_iter();
    let mock = mock::server(move |req| {
        if req.line.ends_with("/agent/state HTTP/1.1") {
            (200, String::new(), state(id, true).to_string())
        } else {
            assert_eq!(req.line, get_candle(id, "WATCH"));
            responses.next().unwrap()
        }
    })
    .await;
    let api = ApiClient::mock(mock.base.clone(), id, Access::Observe);
    let feed = FixtureFeed::new(Ok(Decimal::new(12_456_789, 6)));
    for (reason, failed, source) in [
        ("checked", false, Some("yahoo")),
        ("checked", false, Some("yahoo")),
        ("feed_unavailable", true, None),
        ("checked", false, Some("yahoo")),
        ("checked", false, Some("yahoo")),
        ("checked", false, Some("zerodha")),
    ] {
        let report = check_entries(&api, &feed, clock).await;
        assert_eq!(report.failed(), failed);
        let report = json!(report);
        assert_eq!(report["tradingWrites"], 0);
        assert_eq!(report["reason"], reason);
        assert!(!report.to_string().contains("private upstream error"));
        assert_eq!(report["missingOrStale"], json!([]));
        if source == Some("yahoo") {
            let candidate = &report["candidates"][0];
            assert_eq!(candidate["reason"], "yahoo_observation_only");
            assert_eq!(
                candidate["observation"],
                json!({"ticker":"WATCH","price":12.456789,"source":"yahoo","observedAt":END})
            );
        } else if source == Some("zerodha") {
            assert_eq!(report["candidates"][0]["observation"], candle("WATCH", 13));
        }
    }
    assert_eq!(feed.calls.get(), 4);
}

#[tokio::test]
async fn authenticated_fallback_supplies_the_exact_bar_to_the_tick_without_relabelling_it() {
    let id = Uuid::from_u128(123);
    let mock = mock::server(move |req| {
        let path = format!("/api/portfolios/{id}/agent");
        if req.line == format!("GET {path}/state HTTP/1.1") {
            return (200, String::new(), state(id, true).to_string());
        }
        if req.line == get_candle(id, "HOLDING") {
            return (200, String::new(), candle("HOLDING", 20).to_string());
        }
        if req.line == get_candle(id, "WATCH") { return relogin(); }
        assert_eq!(req.line, format!("POST {path}/tick HTTP/1.1"));
        let tick: Value = serde_json::from_str(&req.body).unwrap();
        assert_eq!(tick["observations"], json!([candle("HOLDING", 20),
            {"ticker":"WATCH","price":12.456789,"source":"yahoo","observedAt":END}]));
        (200, String::new(), json!({"status":"processed","revision":9,"runId":tick["requestId"],"session":"2026-11-27",
            "windowStart":END,"slot":tick["slot"],"actions":[]}).to_string())
    }).await;
    let feed = FixtureFeed::new(Ok(Decimal::new(124_567_891, 7)));
    let api = ApiClient::mock(mock.base.clone(), id, Access::Execute);
    let result = run_once(&api, &feed, Invocation::Manual {}, clock)
        .await
        .unwrap();
    assert_eq!(result["status"], "processed");
    assert_eq!(feed.calls.get(), 1);
}

#[tokio::test]
async fn stale_yahoo_bars_and_ineligible_api_calls_cannot_supply_a_fallback_price() {
    let id = Uuid::from_u128(123);
    let mut replies = [
        (204, ""),
        (401, ""),
        (403, "{}"),
        (404, ""),
        (409, r#"{"title":"not-current-candle"}"#),
        (503, "{}"),
        (200, "{}"),
    ]
    .into_iter();
    let mock = mock::server(move |_| {
        let (status, body) = replies.next().unwrap();
        (status, String::new(), body.into())
    })
    .await;
    let api = ApiClient::mock(mock.base.clone(), id, Access::Observe);
    let feed = FixtureFeed {
        offset: -SLOT_WINDOW,
        ..FixtureFeed::new(Ok(Decimal::ONE))
    };
    let state: State = serde_json::from_value(state(id, true)).unwrap();
    let session = state.active_session(clock()).unwrap();
    let read = || {
        get_quote(
            &api,
            &feed,
            Market::India,
            "WATCH",
            &session,
            time(END),
            clock,
        )
    };
    assert!(read().await.unwrap().is_none());
    for _ in 0..6 {
        assert!(read().await.is_err());
    }
    assert_eq!(feed.calls.get(), 1);
}
