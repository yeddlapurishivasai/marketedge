use super::*;
use serde_json::Value;

fn paper_error_code(error: &crate::auth::ApiError) -> &'static str {
    use crate::auth::ApiError;
    match error {
        ApiError::PaperProblem(_, "window_elapsed" | "schedule_fence_rejected") => "window_elapsed",
        ApiError::PaperProblem(_, "relogin-required" | "broker-session-changed"
            | "quote-permission-denied" | "provider-unavailable" | "broker-not-configured"
            | "broker-credential-unavailable" | "no_fresh_candles" | "yahoo_candle_unavailable"
            | "candle_collection_timeout") => "market_data_unavailable",
        ApiError::Status(_, status) if matches!(status.as_u16(), 401 | 403) => "auth_unavailable",
        ApiError::Transport(_) => "api_unavailable",
        ApiError::Status(_, status) if status.is_server_error() => "api_unavailable",
        ApiError::Body("manual-paper-run") => "invalid_receipt",
        _ => "swing_blocked",
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Calendar {
    portfolio_id: Uuid,
    market: Market,
    enabled: bool,
    #[serde(default)]
    version: i32,
    watchlist_clock_ist: String,
    next: Vec<Window>,
}

fn calendar(value: Value, market: Market, id: Uuid) -> Result<Calendar, Box<dyn Error>> {
    let c: Calendar = serde_json::from_value(value)?;
    let mut slots = std::collections::BTreeSet::new();
    if c.market != market
        || c.portfolio_id != id
        || c.watchlist_clock_ist
            != if market == Market::India {
                "22:00"
            } else {
                "05:00"
            }
        || !c.enabled && !c.next.is_empty()
        || c.next.len() > 3
        || c.next.iter().any(|w| {
            !matches!(w.slot.as_str(), "watchlist" | "morning" | "afternoon")
                || !slots.insert(&w.slot)
                || w.expires_at - w.due_at != TimeDelta::minutes(5)
        })
    {
        return Err("unverified embedded schedule binding".into());
    }
    Ok(c)
}

pub(crate) async fn preview(api: &ApiClient, market: Market) -> Result<Value, Box<dyn Error>> {
    let status = api.embedded_status().await?;
    calendar(status.clone(), market, api.portfolio())?;
    Ok(status)
}

pub(crate) async fn native_tick(market: Market, lane: &str) -> Result<(), Box<dyn Error>> {
    let mut api = ApiClient::embedded_market(market)?;
    if lane == "watchlist" {
        return native_watchlist_with(&mut api, market, async |api, market| {
            planner::nightly_review_from_owner(api, market).await
        })
        .await;
    }
    native_tick_with(
        &mut api,
        market,
        lane,
        async |api, version| api.native_paper_run(version).await,
        &mut std::io::stdout(),
    )
    .await
}

async fn native_watchlist_with(
    api: &mut ApiClient,
    market: Market,
    update: impl AsyncFn(&ApiClient, Market) -> Result<Value, String>,
) -> Result<(), Box<dyn Error>> {
    let run_id = Uuid::new_v4();
    api.watchlist_run = Some(run_id);
    println!(
        "{}",
        serde_json::json!({"status":"started","workflow":"watchlist","market":market,"runId":run_id})
    );
    let result = update(api, market).await?;
    println!("{}", serde_json::to_string(&result)?);
    if result.pointer("/telegram/sent").and_then(Value::as_bool) != Some(true) {
        return Err("Watchlist run completed, but Telegram delivery is unconfirmed. Check Activity; do not automatically rerun.".into());
    }
    Ok(())
}

async fn native_tick_with(
    api: &mut ApiClient,
    market: Market,
    lane: &str,
    paper_run: impl AsyncFn(&ApiClient, i32) -> Result<Value, crate::auth::ApiError>,
    output: &mut impl std::io::Write,
) -> Result<(), Box<dyn Error>> {
    if lane != "paper" {
        return Err("unknown native schedule lane".into());
    }
    let c = calendar(api.embedded_status().await?, market, api.portfolio())?;
    if !c.enabled {
        eprintln!("claw schedule: {market:?} paper disabled");
        return Ok(());
    }
    if c.version < 1 {
        return Err("verified native schedule version required".into());
    }
    let now = Utc::now();
    let w = c
        .next
        .iter()
        .find(|w| w.expires_at > now && w.due_at <= now && w.slot != "watchlist");
    let Some(w) = w else {
        return report_paper(&paper_run(api, c.version).await?, output);
    };
    let Response { job } = api.embedded_claim(false, market).await?;
    let Some(job) = job else {
        return report_paper(&paper_run(api, c.version).await?, output);
    };
    if job.job_id.is_nil()
        || job.market != market
        || job.portfolio_id != api.portfolio()
        || job.window.session != w.session
        || job.window.slot != w.slot
        || job.window.due_at != w.due_at
        || job.window.expires_at != w.expires_at
    {
        return Err("embedded claim does not match verified opportunity".into());
    }
    let remaining = (w.expires_at - Utc::now()).to_std().unwrap_or_default();
    api.guard_job(Some(job.job_id));
    let mut api_error = None;
    let result = tokio::time::timeout(remaining, async {
        let r = paper_run(api, c.version).await.map_err(|why| {
            let code = paper_error_code(&why);
            eprintln!("claw schedule: {market:?} {} {why}", w.slot);
            api_error = Some(why);
            code
        })?;
        if matches!(
            r["status"].as_str(),
            Some("processed" | "already_processed")
        ) && r["windowStart"]
            .as_str()
            .and_then(|v| v.parse::<DateTime<Utc>>().ok())
            == Some(w.due_at)
            && r["session"] == serde_json::json!(w.session)
        {
            if r["actions"].as_array().is_some_and(|a| {
                a.iter().any(|x| {
                    matches!(
                        x["reason"].as_str(),
                        Some(
                            "missing_holding_marks"
                                | "no_fresh_holding_mark"
                                | "no_fresh_entry_mark"
                                | "risk_off_no_fresh_mark"
                        )
                    )
                })
            }) {
                Err("market_data_unavailable")
            } else {
                Ok(r)
            }
        } else {
            Err("invalid_receipt")
        }
    })
    .await;
    api.guard_job(None);
    let result = result.unwrap_or(Err("window_elapsed"));
    let error = result.as_ref().err().copied();
    api.embedded_finish(false, job.job_id, error).await?;
    eprintln!(
        "claw schedule: {market:?} {} {}",
        w.slot,
        error.unwrap_or("succeeded")
    );
    match error {
        None => report_paper(&result?, output),
        Some(e) => Err(match api_error {
            Some(detail) => format!("{e}: {detail}").into(),
            None => e.into(),
        }),
    }
}

fn report_paper(result: &Value, output: &mut impl std::io::Write) -> Result<(), Box<dyn Error>> {
    writeln!(output, "{}", serde_json::to_string(result)?)?;
    if matches!(
        result["status"].as_str(),
        Some("market_closed" | "waiting_for_first_candle")
    ) {
        return Ok(());
    }
    if result.pointer("/telegram/sent").and_then(Value::as_bool) == Some(true) {
        return Ok(());
    }
    match result.pointer("/telegram/status").and_then(Value::as_str) {
        Some("disabled") => {
            eprintln!("claw schedule: paper completed; Telegram notifications disabled or no enabled verified topic");
            return Ok(());
        }
        Some("deferred") => {
            eprintln!("claw schedule: no-action notification deferred to the end-of-session digest");
            return Ok(());
        }
        _ => {}
    }
    Err("Paper run completed, but Telegram delivery is unconfirmed. Check Activity and Telegram deliveries; do not automatically rerun the paper evaluation.".into())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::auth::{Access, mock};
    use serde_json::json;
    use std::cell::Cell;

    #[tokio::test]
    async fn every_watchlist_trigger_runs_once_with_a_fresh_invocation_and_without_slot_claims() {
        let http =
            mock::server(|_| panic!("watchlist trigger must not query or claim the nightly slot"))
                .await;
        let mut api = ApiClient::mock(http.base.clone(), Uuid::from_u128(42), Access::Plan);
        let ids = std::cell::RefCell::new(std::collections::BTreeSet::new());
        for market in [Market::India, Market::Us] {
            for _ in 0..2 {
                native_watchlist_with(&mut api, market, async |bound, actual| {
                    assert_eq!(actual, market);
                    assert!(ids.borrow_mut().insert(bound.watchlist_run.unwrap()));
                    Ok(serde_json::json!({"status":"no_new_picks","telegram":{"sent":true}}))
                })
                .await
                .unwrap();
            }
        }
        assert_eq!(ids.borrow().len(), 4);
        assert!(http.received.lock().unwrap().is_empty());
    }

    #[tokio::test]
    async fn watchlist_failure_or_unconfirmed_delivery_is_not_a_success_or_a_retry() {
        let http = mock::server(|_| panic!("no slot API call expected")).await;
        let mut api = ApiClient::mock(http.base.clone(), Uuid::from_u128(42), Access::Plan);
        let calls = Cell::new(0);
        let failed = native_watchlist_with(&mut api, Market::Us, async |_, _| {
            calls.set(calls.get() + 1);
            Err("fixture workflow failed".into())
        })
        .await;
        assert!(failed.is_err());
        let unconfirmed = native_watchlist_with(&mut api, Market::Us, async |_, _| {
            calls.set(calls.get() + 1);
            Ok(serde_json::json!({"status":"updated","telegram":{"status":"unconfirmed"}}))
        })
        .await;
        assert!(unconfirmed.is_err());
        assert_eq!(calls.get(), 2);
    }

    #[tokio::test]
    async fn paper_dispatch_is_repeatable_without_a_due_window_or_slot_claim() {
        let portfolio = Uuid::from_u128(42);
        for (market, clock) in [(Market::India, "22:00"), (Market::Us, "05:00")] {
            let http = mock::server(move |req| {
                assert!(req.line.starts_with("GET ") && req.line.contains("/claw-schedule "));
                (
                    200,
                    String::new(),
                    json!({"portfolioId":portfolio,"market":market,
                    "enabled":true,"version":3,"watchlistClockIst":clock,"next":[]})
                    .to_string(),
                )
            })
            .await;
            let mut api = ApiClient::mock(http.base.clone(), portfolio, Access::Plan);
            let calls = Cell::new(0);
            for _ in 0..20 {
                native_tick_with(&mut api, market, "paper", async |_, version| {
                    assert_eq!(version, 3);
                    calls.set(calls.get() + 1);
                    Ok(json!({"status":"processed","telegram":{"status":"deferred","sent":false}}))
                }, &mut Vec::new())
                .await
                .unwrap();
            }
            assert_eq!(calls.get(), 20);
        }
    }

    #[tokio::test]
    async fn disabled_paper_schedule_and_invalid_binding_do_not_dispatch() {
        let portfolio = Uuid::from_u128(42);
        for (enabled, bound) in [(false, portfolio), (true, Uuid::from_u128(99))] {
            let http = mock::server(move |_| {
                (
                    200,
                    String::new(),
                    json!({"portfolioId":bound,"market":"india","enabled":enabled,"version":1,
                    "watchlistClockIst":"22:00","next":[]})
                    .to_string(),
                )
            })
            .await;
            let mut api = ApiClient::mock(http.base.clone(), portfolio, Access::Plan);
            let result = native_tick_with(
                &mut api,
                Market::India,
                "paper",
                async |_, _| {
                    panic!("disabled or unbound schedule must not dispatch");
                },
                &mut Vec::new(),
            )
            .await;
            assert_eq!(result.is_ok(), !enabled);
        }
    }

    #[tokio::test]
    async fn a_consumed_slot_does_not_limit_another_paper_request() {
        let portfolio = Uuid::from_u128(42);
        let due = Utc::now() - TimeDelta::seconds(10);
        let http = mock::server(move |req| {
            let response = if req.line.contains("/claw-schedule ") {
                json!({"portfolioId":portfolio,"market":"india","enabled":true,"version":7,
                    "watchlistClockIst":"22:00","next":[{"session":due.date_naive(),"slot":"morning",
                        "dueAt":due,"expiresAt":due+TimeDelta::minutes(5)}]})
            } else {
                assert!(req.line.starts_with("POST ") && req.line.contains("/claw-schedule/paper/claim "));
                json!({"job":null})
            };
            (200, String::new(), response.to_string())
        }).await;
        let mut api = ApiClient::mock(http.base.clone(), portfolio, Access::Plan);
        let calls = Cell::new(0);
        native_tick_with(
            &mut api,
            Market::India,
            "paper",
            async |_, version| {
                assert_eq!(version, 7);
                calls.set(calls.get() + 1);
                Ok(json!({"status":"already_processed","telegram":{"status":"sent","sent":true}}))
            },
            &mut Vec::new(),
        )
        .await
        .unwrap();
        assert_eq!(calls.get(), 1);
    }

    #[tokio::test]
    async fn unavailable_paper_data_is_an_error_not_a_success_or_retry() {
        let portfolio = Uuid::from_u128(42);
        let http = mock::server(move |_| {
            (
                200,
                String::new(),
                json!({"portfolioId":portfolio,"market":"india","enabled":true,"version":1,
                "watchlistClockIst":"22:00","next":[]})
                .to_string(),
            )
        })
        .await;
        let mut api = ApiClient::mock(http.base.clone(), portfolio, Access::Plan);
        let calls = Cell::new(0);
        let result = native_tick_with(
            &mut api,
            Market::India,
            "paper",
            async |_, _| {
                calls.set(calls.get() + 1);
                Err(crate::auth::ApiError::Configuration(
                    "fixture candle unavailable",
                ))
            },
            &mut Vec::new(),
        )
        .await;
        assert!(result.is_err());
        assert_eq!(calls.get(), 1);
    }

    async fn due_paper_api(slot: &'static str) -> (mock::Server, ApiClient, DateTime<Utc>) {
        let portfolio = Uuid::from_u128(42);
        let job = Uuid::from_u128(43);
        let due = Utc::now() - TimeDelta::seconds(10);
        let window = json!({"session":due.date_naive(),"slot":slot,
            "dueAt":due,"expiresAt":due+TimeDelta::minutes(5)});
        let http = mock::server(move |req| {
            let response = if req.line.starts_with("GET ") && req.line.contains("/claw-schedule ") {
                json!({"portfolioId":portfolio,"market":"india","enabled":true,"version":7,
                    "watchlistClockIst":"22:00","next":[window]})
            } else if req.line.contains("/claw-schedule/paper/claim ") {
                json!({"job":{"jobId":job,"portfolioId":portfolio,"market":"india","window":window}})
            } else {
                assert!(req.line.contains("/claw-schedule/paper/finish "));
                assert!(!req.headers.to_ascii_lowercase().contains("x-marketedge-schedule-job"));
                json!({})
            };
            (200, String::new(), response.to_string())
        }).await;
        let api = ApiClient::mock(http.base.clone(), portfolio, Access::Plan);
        (http, api, due)
    }

    #[tokio::test]
    async fn both_india_slots_finish_once_with_actionable_errors_and_never_retry() {
        use crate::auth::ApiError;
        use reqwest::StatusCode;

        for slot in ["morning", "afternoon"] {
            for (error, code, detail) in [
                (ApiError::PaperProblem(StatusCode::CONFLICT, "relogin-required"), "market_data_unavailable", "relogin-required"),
                (ApiError::PaperProblem(StatusCode::SERVICE_UNAVAILABLE, "yahoo_candle_unavailable"), "market_data_unavailable", "yahoo_candle_unavailable"),
                (ApiError::Status("manual-paper-run", StatusCode::UNAUTHORIZED), "auth_unavailable", "HTTP 401"),
                (ApiError::Status("manual-paper-run", StatusCode::SERVICE_UNAVAILABLE), "api_unavailable", "HTTP 503"),
                (ApiError::Transport("manual-paper-run"), "api_unavailable", "HTTP transport failed"),
                (ApiError::Body("manual-paper-run"), "invalid_receipt", "invalid or oversized response"),
                (ApiError::PaperProblem(StatusCode::CONFLICT, "native_schedule_changed"), "swing_blocked", "native_schedule_changed"),
            ] {
                let (http, mut api, _) = due_paper_api(slot).await;
                let calls = Cell::new(0);
                let error = std::cell::RefCell::new(Some(error));
                let result = native_tick_with(&mut api, Market::India, "paper", async |_, version| {
                    assert_eq!(version, 7);
                    calls.set(calls.get() + 1);
                    Err(error.borrow_mut().take().expect("paper run must not retry"))
                }, &mut Vec::new()).await.unwrap_err().to_string();
                assert!(result.starts_with(code), "{result}");
                assert!(result.contains(detail), "{result}");
                assert_eq!(calls.get(), 1);
                let received = http.received.lock().unwrap();
                let finished: Vec<_> = received.iter().filter(|r| r.line.contains("/paper/finish ")).collect();
                assert_eq!(finished.len(), 1);
                assert_eq!(serde_json::from_str::<Value>(&finished[0].body).unwrap(),
                    json!({"jobId":Uuid::from_u128(43),"status":"failed","errorCode":code}));
            }
        }
    }

    #[tokio::test]
    async fn both_india_slots_accept_valid_receipts_and_reject_missing_marks() {
        for slot in ["morning", "afternoon"] {
            for (status, actions, code) in [
                ("processed", json!([]), None),
                ("already_processed", json!([]), None),
                ("processed", json!([{"reason":"missing_holding_marks"}]), Some("market_data_unavailable")),
                ("processed", json!([{"reason":"no_fresh_entry_mark"}]), Some("market_data_unavailable")),
                ("market_closed", json!([]), Some("invalid_receipt")),
            ] {
                let (http, mut api, due) = due_paper_api(slot).await;
                let calls = Cell::new(0);
                let mut output = Vec::new();
                let result = native_tick_with(&mut api, Market::India, "paper", async |_, _| {
                    calls.set(calls.get() + 1);
                    Ok(json!({"status":status,"windowStart":due,"session":due.date_naive(),"actions":actions,
                        "telegram":{"sent":true,"status":"sent"}}))
                }, &mut output).await;
                assert_eq!(result.is_err(), code.is_some());
                assert_eq!(calls.get(), 1);
                if code.is_none() {
                    let printed: Value = serde_json::from_slice(&output).unwrap();
                    assert_eq!(printed["status"], status);
                    assert_eq!(printed["telegram"]["sent"], true);
                }
                let received = http.received.lock().unwrap();
                let finished: Vec<_> = received.iter().filter(|r| r.line.contains("/paper/finish ")).collect();
                assert_eq!(finished.len(), 1);
                let body: Value = serde_json::from_str(&finished[0].body).unwrap();
                assert_eq!(body["errorCode"], json!(code));
                assert_eq!(body["status"], if code.is_some() { "failed" } else { "succeeded" });
            }
        }
    }

    #[tokio::test]
    async fn both_india_slots_print_committed_receipts_without_retrying_unconfirmed_delivery() {
        for slot in ["morning", "afternoon"] {
            let (http, mut api, due) = due_paper_api(slot).await;
            let calls = Cell::new(0);
            let receipt = json!({"status":"processed","windowStart":due,"session":due.date_naive(),
                "actions":[],"telegram":{"sent":false,"status":"uncertain"}});
            let mut output = Vec::new();
            let error = native_tick_with(&mut api, Market::India, "paper", async |_, _| {
                calls.set(calls.get() + 1);
                Ok(receipt.clone())
            }, &mut output).await.unwrap_err().to_string();
            assert!(error.contains("Telegram delivery is unconfirmed"));
            assert!(error.contains("do not automatically rerun"));
            assert_eq!(calls.get(), 1);
            assert_eq!(serde_json::from_slice::<Value>(&output).unwrap(), receipt);
            let received = http.received.lock().unwrap();
            let finished: Vec<_> = received.iter().filter(|r| r.line.contains("/paper/finish ")).collect();
            assert_eq!(finished.len(), 1);
            assert_eq!(serde_json::from_str::<Value>(&finished[0].body).unwrap(),
                json!({"jobId":Uuid::from_u128(43),"status":"succeeded","errorCode":null}));
        }
    }

    #[test]
    fn paper_receipt_output_distinguishes_delivery_from_execution() {
        for status in ["processed", "already_processed"] {
            for telegram in [
                json!({"status":"sent","sent":true}),
                json!({"status":"disabled","sent":false}),
                json!({"status":"deferred","sent":false}),
                json!({"status":"pending","sent":false}),
                json!({"status":"uncertain","sent":false}),
                Value::Null,
            ] {
                let confirmed = telegram["sent"] == true
                    || matches!(telegram["status"].as_str(), Some("disabled" | "deferred"));
                let receipt = json!({"status":status,"runId":Uuid::from_u128(1),"actions":[],
                    "telegram":telegram});
                let mut output = Vec::new();
                let result = report_paper(&receipt, &mut output);
                assert_eq!(result.is_ok(), confirmed);
                assert_eq!(serde_json::from_slice::<Value>(&output).unwrap(), receipt);
                if let Err(error) = result {
                    assert!(error.to_string().contains("do not automatically rerun"));
                }
            }
        }
        let mut output = Vec::new();
        assert!(
            report_paper(
                &json!({"status":"market_closed","tradingWrites":0}),
                &mut output
            )
            .is_ok()
        );
        assert!(
            report_paper(
                &json!({"status":"waiting_for_first_candle","tradingWrites":0}),
                &mut output
            )
            .is_ok()
        );
    }

    #[tokio::test]
    async fn claimed_us_morning_prints_receipt_and_finishes_trades_even_if_delivery_is_unconfirmed()
    {
        for sent in [true, false] {
            let portfolio = Uuid::from_u128(42);
            let job_id = Uuid::from_u128(43);
            let due = Utc::now() - TimeDelta::seconds(10);
            let window = json!({"session":due.date_naive(),"slot":"morning",
                "dueAt":due,"expiresAt":due+TimeDelta::minutes(5)});
            let http = mock::server(move |req| {
                let response = if req.line.contains("/claw-schedule ") {
                    json!({"portfolioId":portfolio,"market":"us","enabled":true,"version":7,
                        "watchlistClockIst":"05:00","next":[window.clone()]})
                } else if req.line.contains("/claw-schedule/paper/claim ") {
                    json!({"job":{"jobId":job_id,"portfolioId":portfolio,"market":"us","window":window}})
                } else {
                    assert!(req.line.contains("/claw-schedule/paper/finish "));
                    assert_eq!(                    serde_json::from_str::<Value>(&req.body).unwrap(), json!({"jobId":job_id,"status":"succeeded","errorCode":null}));
                    json!({})
                };
                (200, String::new(), response.to_string())
            }).await;
            let mut api = ApiClient::mock(http.base.clone(), portfolio, Access::Plan);
            let calls = Cell::new(0);
            let receipt = json!({"status":"processed","runId":Uuid::from_u128(1),
                "session":due.date_naive(),"windowStart":due,"slot":"morning","actions":[],
                "telegram":{"sent":sent,"status":if sent {"sent"} else {"uncertain"}}});
            let mut output = Vec::new();
            let result = native_tick_with(
                &mut api,
                Market::Us,
                "paper",
                async |_, version| {
                    assert_eq!(version, 7);
                    calls.set(calls.get() + 1);
                    Ok(receipt.clone())
                },
                &mut output,
            )
            .await;
            assert_eq!(result.is_ok(), sent);
            assert_eq!(calls.get(), 1);
            assert_eq!(serde_json::from_slice::<Value>(&output).unwrap(), receipt);
            assert_eq!(
                http.received
                    .lock()
                    .unwrap()
                    .iter()
                    .filter(|r| r.line.contains("/claw-schedule"))
                    .count(),
                3
            );
        }
    }
}
