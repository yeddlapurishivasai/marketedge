use super::*;

const ACCEPTED: Uuid = Uuid::from_u128(77);

#[tokio::test]
async fn no_new_picks_is_not_a_skipped_delivery_or_a_reason_to_rerun_planning() {
    let receipt = json!({"status":"no_new_picks","planId":ACCEPTED,"targetSession":DAY,"added":[],
        "runSummary":{"screenedCount":237,"shortlistedTickers":["A","B"],"selectedTickers":[]}});
    let result = with_delivery(receipt.clone(), async |id, status, summary| {
        assert_eq!((id, status), (ACCEPTED, "no_new_picks"));
        assert_eq!(json!(summary), receipt["runSummary"]);
        Ok(json!({"sent":true,"count":1}))
    }).await;
    assert_eq!(result["telegram"]["count"], 1);
    assert_eq!(result["added"], json!([]));
    let failure = with_delivery(receipt, async |_, _, summary| {
        assert!(summary.is_some());
        Err(ApiError::Transport("telegram/watchlist"))
    }).await;
    assert_eq!(failure["status"], "no_new_picks");
    assert_eq!(failure["telegram"]["status"], "unconfirmed");
    assert_eq!(failure["telegram"]["retry"], false);
}

#[tokio::test]
async fn explicit_update_adds_new_picks_without_replacing_the_accepted_watchlist() {
    for m in [Market::India, Market::Us] {
        let mut first = ranked("MANKIND");
        first["finalists"].as_array_mut().unwrap().push(json!({
            "rank":2,"ticker":"B","comparison":PRIVATE,"verify":"Check prior resistance."
        }));
        let screened = preview_screen(m, &["MANKIND".into(), "B".into(), "C".into(), "D".into()]);
        let f = Fixture::new(m, screened,
            envelope(first), envelope(selection(Some("MANKIND"))), "trailing-too-large").await;
        let api = ApiClient::mock(f.api.base.clone(), ID, Access::Plan);
        let result = update_once(&api, m, || Ok(Provider::mock(f.foundry.base.clone()))).await.unwrap();
        assert_eq!(result["status"], "updated");
        assert_eq!(result["receipt"]["added"], json!(["MANKIND"]));
        assert_eq!(result["receipt"]["alreadyWaiting"], json!(["CUPID"]));
        let expected = json!({"screenedCount":4,"shortlistedTickers":["MANKIND","B"],"selectedTickers":["MANKIND"]});
        assert_eq!(result["runSummary"], expected);
        assert!(result["receipt"].get("runSummary").is_none());
        let delivered = with_delivery(result, async |id, status, summary| {
            assert_eq!((id, status), (ACCEPTED, "updated"));
            assert_eq!(json!(summary), expected);
            assert!(!json!(summary).to_string().contains(PRIVATE));
            Ok(json!({"sent":true}))
        }).await;
        assert_eq!(delivered["telegram"]["sent"], true);
        assert_eq!(f.calls(), 2);
        assert_eq!(f.submits(), 0);
        let requests = f.api.received.lock().unwrap();
        let saved: Value = serde_json::from_str(&requests.iter()
            .find(|r| r.line.contains("/preview/save ")).unwrap().body).unwrap();
        assert_eq!(saved["tickers"], json!(["MANKIND"]));
    }
}

#[tokio::test]
async fn explicit_no_new_picks_keeps_screening_counts_and_shortlisted_rejections() {
    let market = Market::India;
    for screened in [true, false] {
        let names = if screened { vec!["A".into(), "B".into()] } else { vec![] };
        let mut first = ranked("A");
        first["finalists"].as_array_mut().unwrap().push(json!({
            "rank":2,"ticker":"B","comparison":PRIVATE,"verify":"Check prior resistance."
        }));
        let f = Fixture::new(market, preview_screen(market, &names),
            envelope(first), envelope(selection(None)),
            if screened { "trailing-too-large" } else { "" }).await;
        let api = ApiClient::mock(f.api.base.clone(), ID, Access::Plan);
        let result = update_once(&api, market, || Ok(Provider::mock(f.foundry.base.clone()))).await.unwrap();
        assert_eq!(result["status"], "no_new_picks");
        assert_eq!(result["added"], json!([]));
        let expected = json!({"screenedCount":names.len(),"shortlistedTickers":names,"selectedTickers":[]});
        assert_eq!(result["runSummary"], expected);
        let delivered = with_delivery(result, async |id, status, summary| {
            assert_eq!((id, status), (ACCEPTED, "no_new_picks"));
            assert_eq!(json!(summary), expected);
            Ok(json!({"sent":true}))
        }).await;
        assert_eq!(delivered["telegram"]["sent"], true);
        assert_eq!(f.calls(), if screened { 2 } else { 0 });
        assert_eq!(f.submits(), 0);
    }
}

#[tokio::test]
async fn explicit_publish_and_known_no_screen_replay_deliver_this_runs_summary() {
    let market = Market::India;
    for replay in [false, true] {
        let f = Fixture::new(market, screen(market, &["A".into()]),
            envelope(ranked("A")), envelope(selection(Some("A"))),
            if replay { "replay-after-initial-screen" } else { "" }).await;
        let api = ApiClient::mock(f.api.base.clone(), ID, Access::Plan);
        let result = update_once(&api, market, || Ok(Provider::mock(f.foundry.base.clone()))).await.unwrap();
        let expected = if replay {
            json!({"screenedCount":0,"shortlistedTickers":[],"selectedTickers":[]})
        } else {
            json!({"screenedCount":1,"shortlistedTickers":["A"],"selectedTickers":["A"]})
        };
        assert_eq!(result["runSummary"], expected);
        assert!(result["receipt"].get("runSummary").is_none());
        let delivered = with_delivery(result, async |id, status, summary| {
            assert_eq!(id, Uuid::from_u128(32));
            assert_eq!(status, if replay { "already_published" } else { "published" });
            assert_eq!(json!(summary), expected);
            Ok(json!({"sent":true}))
        }).await;
        assert_eq!(delivered["telegram"]["sent"], true);
        assert_eq!(f.calls(), if replay { 0 } else { 2 });
    }
}

#[tokio::test]
async fn explicit_concurrent_replay_delivers_measured_screening_without_claiming_another_runs_selection() {
    let market = Market::India;
    for failure in ["receipt-on-finalists", "replay-on-submit"] {
        let mut first = ranked("A");
        first["finalists"].as_array_mut().unwrap().push(json!({
            "rank":2,"ticker":"B","comparison":PRIVATE,"verify":"Check prior resistance."
        }));
        let f = Fixture::new(market, screen(market, &["A".into(), "B".into(), "C".into(), "D".into()]),
            envelope(first), envelope(selection(Some("A"))), failure).await;
        let api = ApiClient::mock(f.api.base.clone(), ID, Access::Plan);
        let result = update_once(&api, market, || Ok(Provider::mock(f.foundry.base.clone()))).await.unwrap();
        let expected = json!({"screenedCount":4,"shortlistedTickers":["A","B"],"selectedTickers":[]});
        assert_eq!(result["status"], "already_published");
        assert_eq!(result["receipt"]["tickers"], json!(["WAITING"]));
        assert_eq!(result["runSummary"], expected);
        let delivered = with_delivery(result, async |id, status, summary| {
            assert_eq!(id, Uuid::from_u128(32));
            assert_eq!(status, "already_published");
            assert_eq!(json!(summary), expected);
            assert!(!json!(summary).to_string().contains(PRIVATE));
            Ok(json!({"sent":true}))
        }).await;
        assert_eq!(delivered["telegram"]["sent"], true);
        assert_eq!(f.calls(), if failure == "receipt-on-finalists" { 1 } else { 2 });
    }
}

#[tokio::test]
async fn delivery_rejects_invalid_metadata_explicitly_without_sending_or_retrying() {
    let valid = json!({"screenedCount":237,"shortlistedTickers":["A","B"],"selectedTickers":["A"]});
    let mut invalid = vec![json!(false), json!([]), json!({})];
    let mut missing_count = valid.clone();
    missing_count.as_object_mut().unwrap().remove("screenedCount");
    invalid.push(missing_count);
    for patch in [
        json!({"screenedCount":-1}),
        json!({"screenedCount":"237"}),
        json!({"screenedCount":237.0}),
        json!({"screenedCount":false}),
        json!({"screenedCount":null}),
        json!({"screenedCount":1}),
        json!({"screenedCount":0}),
        json!({"shortlistedTickers":["A","A"]}),
        json!({"selectedTickers":["A","A"]}),
        json!({"shortlistedTickers":[" A"]}),
        json!({"shortlistedTickers":["a"]}),
        json!({"selectedTickers":["C"]}),
        json!({"selectedTickers":null}),
        json!({"shortlistedTickers":[1]}),
        json!({"shortlistedTickers":(0..11).map(|i|format!("S{i}")).collect::<Vec<_>>()}),
        json!({"selectedTickers":(0..11).map(|i|format!("S{i}")).collect::<Vec<_>>()}),
        json!({"rationale":PRIVATE}),
    ] {
        let mut summary = valid.clone();
        summary.as_object_mut().unwrap().extend(patch.as_object().unwrap().clone());
        invalid.push(summary);
    }
    for summary in invalid {
        let result = with_delivery(json!({"status":"published","receipt":{"planId":ACCEPTED},"runSummary":summary}),
            async |_, _, _| { panic!("invalid metadata must never reach delivery") }).await;
        assert_eq!(result["status"], "published");
        assert_eq!(result["telegram"]["status"], "not_sent");
        assert_eq!(result["telegram"]["retry"], false);
        assert!(!result["telegram"].to_string().contains(PRIVATE));
    }
    for summary in [None, Some(Value::Null)] {
        let mut result = json!({"status":"already_published","receipt":{"planId":ACCEPTED}});
        if let Some(summary) = summary { result["runSummary"] = summary; }
        let delivered = with_delivery(result, async |_, _, summary| {
            assert!(summary.is_none());
            Ok(json!({"sent":true}))
        }).await;
        assert_eq!(delivered["telegram"]["sent"], true);
    }
}

fn preview_screen(m: Market, names: &[String]) -> Value {
    let mut s = screen(m, names);
    s["preview"] = json!(true);
    s["acceptedPlanId"] = json!(ACCEPTED);
    s
}

impl Fixture {
    async fn preview(&self, market: Market) -> Result<Value> {
        let client = ApiClient::mock(self.api.base.clone(), ID, Access::Plan);
        let mode = RunMode::parse(&["--force".to_owned()])?;
        orchestrate(&client, market, mode, || {
            Ok(Provider::mock(self.foundry.base.clone()))
        })
        .await
        .map(|report| json!(report))
    }

    fn assert_preview_routes(&self, expected: &[&str]) {
        let rs = self.api.received.lock().unwrap();
        let prefix = format!("/api/portfolios/{ID}/agent/");
        let actual: Vec<_> = rs
            .iter()
            .filter(|r| r.line != "POST /token HTTP/1.1")
            .map(|r| {
                let path = r
                    .line
                    .split_whitespace()
                    .nth(1)
                    .unwrap()
                    .strip_prefix(&prefix)
                    .unwrap();
                let method = if path == "preview/screen" {
                    "GET"
                } else {
                    "POST"
                };
                assert!(r.line.starts_with(&format!("{method} ")));
                assert!(
                    r.headers
                        .to_ascii_lowercase()
                        .contains("authorization: bearer mock-token")
                );
                path
            })
            .collect();
        assert_eq!(actual, expected);
    }
}

#[test]
fn force_is_manual_only() {
    for args in [
        ["--force", PREV],
        [PREV, "--force"],
        ["--force", "--force"],
        ["--force", "--test-max-micro-usd=200000"],
    ] {
        assert!(RunMode::parse(&args.map(str::to_owned)).is_err());
    }
    assert_eq!(RunMode::parse(&[]).unwrap(), RunMode::Prepare(None));
    assert_eq!(
        RunMode::parse(&[PREV.to_owned()]).unwrap(),
        RunMode::Prepare(Some(PREV.parse().unwrap()))
    );
    assert_eq!(
        RunMode::parse(&["--force".to_owned()]).unwrap(),
        RunMode::Preview
    );
}

#[tokio::test]
async fn funded_manual_preview_can_finish_both_passes_beyond_2048_without_a_retry() {
    let m = Market::India;
    let mut s = preview_screen(m, &["A".into(), "B".into()]);
    s["testMaxMicroUsd"] = json!(200_000);
    let mut first = envelope(ranked("B"));
    let mut final_reply = envelope(selection(Some("B")));
    first["usage"]["output_tokens"] = json!(3_300);
    final_reply["usage"]["output_tokens"] = json!(4_096);
    let f = Fixture::new(m, s, first, final_reply, "funded-grant").await;
    let responses = chat(&f, m, vec![force_call(), force_call()]).await;
    let result = &responses[0]["result"]["structuredContent"];
    assert_eq!(result["eligibleCount"], 2);
    assert_eq!(result["rankedTickers"], json!(["B"]));
    assert_eq!(result["proposedWatchlist"][0]["ticker"], "B");
    assert_eq!(result["published"], false);
    assert_eq!(responses[1]["result"]["isError"], true);
    assert_eq!(f.calls(), 2);
    f.assert_preview_routes(&[
        "preview/screen",
        "preview/reserve",
        "preview/finalists",
        "preview/save",
        "preview/screen",
        "preview/reserve",
    ]);
    let paid = f.foundry.received.lock().unwrap();
    let mut full_bound = 0;
    for (i, r) in paid.iter().enumerate() {
        let wire: Value = serde_json::from_str(&r.body).unwrap();
        assert_eq!(wire["max_output_tokens"], 4_096);
        let input = wire["input"].as_str().unwrap();
        let req = Request::new(wire["instructions"].as_str().unwrap(), input, 4_096).unwrap();
        full_bound += req.ceiling();
        assert!(!input.contains("testMaxMicroUsd"));
        if i == 0 {
            let screen: Value = serde_json::from_str(input).unwrap();
            assert_eq!(screen["rows"].as_array().unwrap().len(), 2);
        }
    }
    assert!(full_bound <= 200_000);
}

#[tokio::test]
async fn us_binding_refuses_funded_marker_before_reservation_or_inference() {
    let m = Market::Us;
    for reported_market in [Market::Us, Market::India] {
        let mut s = preview_screen(reported_market, &["A".into()]);
        s["testMaxMicroUsd"] = json!(200_000);
        let f = Fixture::new(m, s, Value::Null, Value::Null, "funded-grant").await;
        assert!(f.preview(m).await.is_err());
        f.assert_preview_routes(&["preview/screen"]);
        assert_eq!(f.calls(), 0);
    }
}

#[tokio::test]
async fn funding_is_exact_optional_server_authority_not_request_or_grant_alone() {
    let m = Market::India;
    for v in [
        Value::Null,
        json!("200000"),
        json!(200000.0),
        json!(false),
        json!(-1),
        json!(150_000),
        json!(199_999),
        json!(200_001),
    ] {
        let mut s = preview_screen(m, &["A".into()]);
        s["testMaxMicroUsd"] = v;
        let f = Fixture::new(m, s, Value::Null, Value::Null, "funded-grant").await;
        assert!(f.preview(m).await.is_err());
        assert_eq!(f.calls(), 0);
        f.assert_preview_routes(&["preview/screen"]);
    }
    for (advertised, grant) in [(true, ""), (true, "higher-grant"), (false, "funded-grant")] {
        let mut s = preview_screen(m, &["A".into()]);
        if advertised {
            s["testMaxMicroUsd"] = json!(200_000);
        }
        let f = Fixture::new(m, s, Value::Null, Value::Null, grant).await;
        assert!(
            f.preview(m)
                .await
                .unwrap_err()
                .to_string()
                .contains("reservation")
        );
        assert_eq!(f.calls(), 0);
        f.assert_preview_routes(&["preview/screen", "preview/reserve"]);
    }
    for day in [None, Some(PREV.parse().unwrap())] {
        for inject_field in [true, false] {
            let mut s = screen(m, &["A".into()]);
            if inject_field {
                s["testMaxMicroUsd"] = json!(200_000);
            }
            let f = Fixture::new(m, s, Value::Null, Value::Null, "funded-grant").await;
            let api = ApiClient::mock(f.api.base.clone(), ID, Access::Plan);
            assert!(
                orchestrate(&api, m, RunMode::Prepare(day), || Ok(Provider::mock(
                    f.foundry.base.clone()
                )))
                .await
                .is_err()
            );
            assert_eq!(f.calls(), 0);
            assert_eq!(
                f.api
                    .received
                    .lock()
                    .unwrap()
                    .iter()
                    .filter(|r| r.line.contains("/screen/reserve"))
                    .count(),
                usize::from(!inject_field)
            );
        }
    }
}

#[tokio::test]
async fn full_preview_returns_validated_proposal_not_an_accepted_receipt_for_both_markets() {
    for m in [Market::India, Market::Us] {
        let names = ["A".to_owned(), "B".to_owned()];
        let mut rank = ranked("A");
        rank["finalists"].as_array_mut().unwrap().push(json!({
            "rank":2,"ticker":"B","comparison":"Wider range than A.","verify":"Check prior resistance."
        }));
        let f = Fixture::new(
            m,
            preview_screen(m, &names),
            envelope(rank),
            envelope(selection(Some("A"))),
            "trailing-too-large",
        )
        .await;
        let result = f.preview(m).await.unwrap();
        let proposal: Selection = decode(selection(Some("A"))).unwrap();
        assert_eq!(
            result,
            json!({
                "status":"preview","published":false,"portfolioId":ID,"targetSession":DAY,
                "acceptedPlanId":ACCEPTED,"eligibleCount":2,"rankedTickers":["A","B"],
                "proposalId":PROPOSAL,
                "reviewedTickers":["A"],"proposedWatchlist":proposal.watchlist
            })
        );
        assert_eq!(f.calls(), 2);
        f.assert_preview_routes(&[
            "preview/screen",
            "preview/reserve",
            "preview/finalists",
            "preview/save",
        ]);
        let paid = f.foundry.received.lock().unwrap();
        for r in paid.iter() {
            let body: Value = serde_json::from_str(&r.body).unwrap();
            assert!(!r.body.contains(&ACCEPTED.to_string()));
            assert!(body.get("previous_response_id").is_none());
            assert_eq!(body["store"], false);
        }
        let deep: Value = serde_json::from_str(&paid[1].body).unwrap();
        let input: Value = serde_json::from_str(deep["input"].as_str().unwrap()).unwrap();
        assert_eq!(input["candidates"].as_array().unwrap().len(), 1);
        assert_eq!(input["candidates"][0]["ticker"], "A");
    }
}

#[tokio::test]
async fn zero_eligible_is_a_free_unpublished_preview() {
    let m = Market::Us;
    let f = Fixture::new(m, preview_screen(m, &[]), Value::Null, Value::Null, "").await;
    let v = f.preview(m).await.unwrap();
    assert_eq!(
        v,
        json!({"status":"preview","published":false,"portfolioId":ID,"targetSession":DAY,
        "acceptedPlanId":ACCEPTED,"eligibleCount":0,"rankedTickers":[],"reviewedTickers":[],"proposedWatchlist":[]})
    );
    f.assert_preview_routes(&["preview/screen", "preview/finalists"]);
    assert_eq!(f.calls(), 0);
}

#[tokio::test]
async fn screening_has_room_beyond_1024_tokens_but_incomplete_responses_never_advance() {
    let m = Market::India;
    for (status, detail, used, expected_error) in [
        ("completed", Value::Null, 1_500, None),
        (
            "incomplete",
            json!({"reason":"max_output_tokens"}),
            FIRST_OUTPUT,
            Some("Screening pass reached the output-token limit"),
        ),
        (
            "incomplete",
            Value::Null,
            FIRST_OUTPUT,
            Some("Screening pass returned incomplete at its output-token limit"),
        ),
        (
            "incomplete",
            json!({"reason":"content_filter"}),
            24,
            Some("Screening pass was stopped by the provider's content filter"),
        ),
        (
            "incomplete",
            json!({"reason":PRIVATE}),
            50,
            Some("Foundry did not complete the screening pass"),
        ),
    ] {
        let mut first = envelope(ranked("A"));
        first["status"] = json!(status);
        first["incomplete_details"] = detail;
        first["usage"]["output_tokens"] = json!(used);
        let f = Fixture::new(
            m,
            preview_screen(m, &["A".into()]),
            first,
            envelope(selection(Some("A"))),
            "",
        )
        .await;
        let result = f.preview(m).await;
        if let Some(prefix) = expected_error {
            let e = result.unwrap_err().to_string();
            assert!(e.starts_with(prefix) && !e.contains(PRIVATE), "{e}");
            assert_eq!(f.calls(), 1);
            f.assert_preview_routes(&["preview/screen", "preview/reserve"]);
        } else {
            let result = result.unwrap();
            assert_eq!(result["published"], false);
            assert_eq!(result["proposedWatchlist"][0]["ticker"], "A");
            let logs = f.foundry.received.lock().unwrap();
            let first: Value = serde_json::from_str(&logs[0].body).unwrap();
            assert_eq!(first["max_output_tokens"], 2_048);
        }
    }

    let mut second = envelope(selection(Some("A")));
    second["status"] = json!("incomplete");
    second["incomplete_details"] = json!({"reason":"max_output_tokens"});
    let f = Fixture::new(
        m,
        preview_screen(m, &["A".into()]),
        envelope(ranked("A")),
        second,
        "",
    )
    .await;
    assert!(
        f.preview(m)
            .await
            .unwrap_err()
            .to_string()
            .starts_with("Chart review reached the output-token limit")
    );
    assert_eq!(f.calls(), 2);
    f.assert_preview_routes(&["preview/screen", "preview/reserve", "preview/finalists"]);
}

#[tokio::test]
async fn preview_never_promotes_an_executor_or_observer_to_planner() {
    let f = mock::server(|_| panic!("must not issue a request")).await;
    for role in [Access::Observe, Access::Execute, Access::Positions] {
        let client = ApiClient::mock(f.base.clone(), ID, role);
        assert!(client.preview_screen().await.is_err());
        assert!(client.preview_reserve(&json!({})).await.is_err());
        assert!(client.preview_finalists(&json!({})).await.is_err());
    }
    assert!(f.received.lock().unwrap().is_empty());
}

#[tokio::test]
async fn unavailable_invalid_or_exhausted_preview_never_falls_back_to_publication() {
    let m = Market::India;
    for (state, calls, route_count) in [
        ("unsupported", 0, 1),
        ("preview/screen", 0, 1),
        ("no-preview-flag", 0, 1),
        ("wrong-preview-flag", 0, 1),
        ("no-accepted-id", 0, 1),
        ("nil-accepted-id", 0, 1),
        ("receipt-on-screen", 0, 1),
        ("incomplete", 0, 1),
        ("wrong-portfolio", 0, 1),
        ("wrong-session", 0, 1),
        ("preview/reserve", 0, 2),
        ("bad-grant", 0, 2),
        ("bad-rank", 1, 2),
        ("preview/finalists", 1, 3),
        ("receipt-on-preview", 1, 3),
        ("scope", 1, 3),
        ("huge", 1, 3),
        ("invalid-proposal", 2, 3),
    ] {
        let mut s = preview_screen(m, &["A".into()]);
        let mut first = envelope(ranked("A"));
        let mut second = envelope(selection(Some("A")));
        match state {
            "no-preview-flag" => {
                s.as_object_mut().unwrap().remove("preview");
            }
            "wrong-preview-flag" => s["preview"] = json!(false),
            "no-accepted-id" => {
                s.as_object_mut().unwrap().remove("acceptedPlanId");
            }
            "nil-accepted-id" => s["acceptedPlanId"] = json!(Uuid::nil()),
            "receipt-on-screen" => s["acceptedPlan"] = receipt_json(false, &[]),
            "incomplete" => s["eligibleCount"] = json!(2),
            "wrong-portfolio" => s["portfolioId"] = json!(Uuid::from_u128(24)),
            "wrong-session" => s["session"]["date"] = json!(PREV),
            "bad-rank" => first = envelope(ranked("UNLISTED")),
            "invalid-proposal" => second = envelope(selection(Some("UNLISTED"))),
            _ => (),
        }
        let f = Fixture::new(m, s, first, second, state).await;
        let message = f.preview(m).await.expect_err(state).to_string();
        assert!(
            !message.contains(PRIVATE),
            "{state}: leaked HTTP error body"
        );
        if matches!(
            state,
            "preview/screen" | "preview/reserve" | "preview/finalists"
        ) {
            assert!(message.starts_with(&format!("{state}: HTTP 409.")));
            assert!(message.contains("Check the current watchlist status"));
            assert!(message.to_lowercase().contains("no automatic retry"));
            assert!(message.contains("budget"));
        }
        assert_eq!(f.calls(), calls, "{state}");
        f.assert_preview_routes(
            &["preview/screen", "preview/reserve", "preview/finalists"][..route_count],
        );
    }
}

#[tokio::test]
async fn repeated_force_cannot_reuse_an_uncertain_paid_reservation() {
    let m = Market::India;
    let f = Fixture::new(
        m,
        preview_screen(m, &["A".into()]),
        Value::Null,
        Value::Null,
        "provider",
    )
    .await;
    assert!(f.preview(m).await.is_err());
    assert!(f.preview(m).await.is_err());
    assert_eq!(f.calls(), 1);
    f.assert_preview_routes(&[
        "preview/screen",
        "preview/reserve",
        "preview/screen",
        "preview/reserve",
    ]);
}

async fn chat(f: &Fixture, market: Market, calls: Vec<Value>) -> Vec<Value> {
    let api = ApiClient::mock(f.api.base.clone(), ID, Access::Plan);
    let preview = ChatPreview {
        market,
        provider: Provider::mock(f.foundry.base.clone()),
    };
    crate::mcp::tests::call_preview_fixture(api, market, preview, false, calls).await
}

async fn paired(f: &Fixture, market: Market, calls: Vec<Value>) -> Vec<Value> {
    let api = ApiClient::mock(f.api.base.clone(), ID, Access::Plan);
    let preview = ChatPreview {
        market,
        provider: Provider::mock(f.foundry.base.clone()),
    };
    crate::mcp::tests::call_preview_fixture(api, market, preview, true, calls).await
}

fn approve_call() -> Value {
    json!({"name":"paper_approve_and_add","arguments":{"proposalId":PROPOSAL,"tickers":["MANKIND"]}})
}

#[tokio::test]
async fn paired_approval_is_separate_from_save_additive_replayable_and_never_uses_foundry() {
    let m = Market::India;
    let f = Fixture::new(
        m,
        preview_screen(m, &["MANKIND".into()]),
        envelope(ranked("MANKIND")),
        envelope(selection(Some("MANKIND"))),
        "",
    )
    .await;
    let responses = paired(&f, m, vec![force_call(), approve_call(), approve_call()]).await;
    assert_eq!(
        responses[0]["result"]["structuredContent"]["proposalId"],
        json!(PROPOSAL)
    );
    assert_eq!(
        responses[0]["result"]["structuredContent"]["published"],
        false
    );
    assert_eq!(responses[1]["result"]["isError"], false);
    let r = &responses[1]["result"]["structuredContent"];
    assert_eq!(r["resultingWatchlist"], json!(["CUPID", "MANKIND"]));
    assert_eq!(r["added"], json!(["MANKIND"]));
    assert_eq!(r["alreadyWaiting"], json!(["CUPID"]));
    assert_eq!(*r, responses[2]["result"]["structuredContent"]);
    assert_eq!(f.calls(), 2);
    let add = format!("preview/{PROPOSAL}/add");
    f.assert_preview_routes(&[
        "preview/screen",
        "preview/reserve",
        "preview/finalists",
        "preview/save",
        &add,
        &add,
    ]);
}

#[tokio::test]
async fn failed_save_never_reports_proposal_id_or_retries_model() {
    let m = Market::India;
    for failure in ["preview/save", "bad-save"] {
        let f = Fixture::new(
            m,
            preview_screen(m, &["A".into()]),
            envelope(ranked("A")),
            envelope(selection(Some("A"))),
            failure,
        )
        .await;
        let r = chat(&f, m, vec![force_call()]).await;
        assert_eq!(r[0]["result"]["isError"], true);
        assert!(
            r[0]["result"]["structuredContent"]
                .get("proposalId")
                .is_none()
        );
        assert!(!r[0].to_string().contains(PRIVATE));
        assert_eq!(f.calls(), 2);
        f.assert_preview_routes(&[
            "preview/screen",
            "preview/reserve",
            "preview/finalists",
            "preview/save",
        ]);
    }
}

#[tokio::test]
async fn paired_prepare_publishes_or_replays_only_on_explicit_manual_mode() {
    let m = Market::Us;
    for prepared in [false, true] {
        let mut s = screen(m, &["A".into()]);
        if prepared {
            s.as_object_mut().unwrap().remove("candidates");
            s.as_object_mut().unwrap().remove("eligibleCount");
            s["acceptedPlan"] = receipt_json(false, &["A".into()]);
        }
        let f = Fixture::new(
            m,
            s,
            envelope(ranked("A")),
            envelope(selection(Some("A"))),
            "",
        )
        .await;
        let call = json!({"name":"paper_prepare_watchlist","arguments":{"mode":"prepare"}});
        let r = paired(&f, m, vec![call]).await;
        assert_eq!(r[0]["result"]["isError"], false);
        assert_eq!(
            r[0]["result"]["structuredContent"],
            receipt_json(!prepared, &["A".into()])
        );
        assert_eq!(f.calls(), if prepared { 0 } else { 2 });
        let api = f.api.received.lock().unwrap();
        assert!(
            api.iter()
                .all(|r| !r.line.contains("scheduledSession") && !r.line.contains("/preview/"))
        );
        assert_eq!(
            api.iter()
                .filter(|r| r.line.contains("/finalists/submit "))
                .count(),
            usize::from(!prepared)
        );
    }
}

#[tokio::test]
async fn paired_add_rejects_stale_or_cross_scope_receipts_without_an_inference_or_retry() {
    let m = Market::India;
    for failure in ["stale-add", "out-of-scope-add"] {
        let f = Fixture::new(m, Value::Null, Value::Null, Value::Null, failure).await;
        let r = paired(&f, m, vec![approve_call()]).await;
        assert_eq!(r[0]["result"]["isError"], true);
        let err = &r[0]["result"]["structuredContent"];
        assert_eq!(err.as_object().unwrap().len(), 1);
        assert!(err["reason"].is_string());
        assert!(!r[0].to_string().contains(PRIVATE));
        assert_eq!(f.calls(), 0);
        f.assert_preview_routes(&[&format!("preview/{PROPOSAL}/add")]);
    }
}

fn force_call() -> Value {
    json!({"name":"paper_force_watchlist_preview","arguments":{"mode":"force"}})
}

#[tokio::test]
async fn chat_dispatch_returns_native_preview_after_free_status_and_cannot_repeat_or_publish() {
    for market in [Market::India, Market::Us] {
        let mut ranking = ranked("A");
        ranking["finalists"].as_array_mut().unwrap().push(json!({
            "rank":2,"ticker":"B","comparison":"Wider range than A.","verify":"Check swing low."
        }));
        let f = Fixture::new(
            market,
            preview_screen(market, &["A".into(), "B".into()]),
            envelope(ranking),
            envelope(selection(Some("A"))),
            "trailing-too-large",
        )
        .await;
        let responses = chat(
            &f,
            market,
            vec![
                json!({"name":"paper_get_context","arguments":{}}),
                force_call(),
                force_call(),
            ],
        )
        .await;
        let status = &responses[0]["result"]["structuredContent"];
        assert_eq!(status["status"], "prepared");
        assert!(status.get("proposedWatchlist").is_none());
        assert_eq!(responses[1]["result"]["isError"], false);
        let proposal: Selection = decode(selection(Some("A"))).unwrap();
        assert_eq!(
            responses[1]["result"]["structuredContent"],
            json!({
                "status":"preview","published":false,"portfolioId":ID,"acceptedPlanId":ACCEPTED,"proposalId":PROPOSAL,
                "targetSession":DAY,"eligibleCount":2,"rankedTickers":["A","B"],"reviewedTickers":["A"],
                "proposedWatchlist":proposal.watchlist
            })
        );
        assert_eq!(responses[2]["result"]["isError"], true);
        assert!(
            responses[2]["result"]["structuredContent"]["reason"]
                .as_str()
                .unwrap()
                .contains("HTTP 409")
        );
        let response = serde_json::to_string(&responses).unwrap();
        for secret in [
            PRIVATE,
            "fake-key",
            "mock-token",
            "dailyCandles",
            "portfolioBrief",
        ] {
            assert!(!response.contains(secret));
        }
        assert_eq!(f.calls(), 2);
        let paths = f
            .api
            .received
            .lock()
            .unwrap()
            .iter()
            .skip(1)
            .map(|r| r.line.split("/agent/").nth(1).unwrap().to_owned())
            .collect::<Vec<_>>();
        assert_eq!(
            paths,
            [
                "screen HTTP/1.1",
                "preview/screen HTTP/1.1",
                "preview/reserve HTTP/1.1",
                "preview/finalists HTTP/1.1",
                "preview/save HTTP/1.1",
                "preview/screen HTTP/1.1",
                "preview/reserve HTTP/1.1"
            ]
        );
    }
}

#[tokio::test]
async fn chat_dispatch_failures_stay_failures_without_retry_or_fabricated_picks() {
    let market = Market::India;
    for (state, calls, routes) in [
        ("bad-grant", 0, 2),
        ("preview/screen", 0, 1),
        ("provider", 1, 2),
        ("huge", 1, 3),
        ("bad-pick", 2, 3),
    ] {
        let f = Fixture::new(
            market,
            preview_screen(market, &["A".into()]),
            envelope(ranked("A")),
            envelope(selection(Some("OUTSIDE"))),
            state,
        )
        .await;
        let responses = chat(&f, market, vec![force_call()]).await;
        let r = &responses[0]["result"];
        assert_eq!(r["isError"], true, "{state}");
        let err = &r["structuredContent"];
        assert_eq!(err.as_object().unwrap().len(), 1);
        assert!(err["reason"].is_string());
        assert!(!r.to_string().contains(PRIVATE));
        assert_eq!(f.calls(), calls);
        f.assert_preview_routes(
            &["preview/screen", "preview/reserve", "preview/finalists"][..routes],
        );
    }
}
