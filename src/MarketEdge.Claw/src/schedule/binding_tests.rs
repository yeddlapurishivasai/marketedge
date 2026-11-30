use super::*;
use crate::auth::mock;
use base64::{Engine, engine::general_purpose::URL_SAFE_NO_PAD};
use serde_json::{Value, json};

const PORTFOLIO: Uuid = Uuid::from_u128(42);
const CLIENT: Uuid = Uuid::from_u128(123); // ApiClient::mock

#[test]
fn cloud_ready_requires_owner_opt_in_and_verified_opportunity_in_this_lane() {
    let ok = json!({"status":"ready","enabled":true,"blockers":[],"next":{"slot":"watchlist"}});
    assert!(ready(&ok, Lane::Planner));
    assert!(!ready(&ok, Lane::Executor));
    for (key, value) in [
        ("enabled", json!(false)),
        ("status", json!("calendar_unavailable")),
        ("blockers", json!(["missing_dedicated_executor_grant"])),
        ("next", Value::Null),
    ] {
        let mut bad = ok.clone();
        bad[key] = value;
        assert!(!ready(&bad, Lane::Planner));
    }
}

fn token(claims: Value) -> String {
    format!(
        "header.{}.signature",
        URL_SAFE_NO_PAD.encode(claims.to_string())
    )
}

fn lane_config(lane: Lane) -> (&'static str, &'static str, Access) {
    match lane {
        Lane::Planner => ("planner", "Portfolio.Plan", Access::Plan),
        Lane::Executor => ("executor", "Portfolio.Execute", Access::Execute),
    }
}

#[tokio::test]
async fn status_binds_both_lanes_even_when_disabled_and_only_reads() {
    for lane in [Lane::Planner, Lane::Executor] {
        for enabled in [true, false] {
            let (name, role, access) = lane_config(lane);
            let prefix = format!("/api/portfolios/{PORTFOLIO}/agent/");
            let http = mock::server_with_token(token(json!({"azp":CLIENT,"roles":[role]})), move |req| {
                let (method, path) = req.line.split_once(' ').unwrap();
                assert_eq!(method, "GET");
                let suffix = path.strip_prefix(&prefix).unwrap().strip_suffix(" HTTP/1.1").unwrap();
                let response = if suffix == format!("schedule/{name}") {
                    json!({"status":if enabled {"ready"} else {"disabled"}, "enabled":enabled, "blockers":[], "version":3})
                } else if lane == Lane::Planner {
                    assert!(suffix.starts_with("calendar?from=") && suffix.contains("&through="));
                    json!({"portfolioId":PORTFOLIO,"market":"india","sessions":[]})
                } else {
                    assert_eq!(suffix, "state");
                    json!({"portfolio":{"id":PORTFOLIO,"market":"india"},"positions":["private"]})
                };
                (200, String::new(), response.to_string())
            }).await;
            let mut api = ApiClient::mock(http.base.clone(), PORTFOLIO, access)
                .with_schedule_identity_check();
            let status = worker(&mut api, Market::India, lane, "--status")
                .await
                .unwrap()
                .unwrap();
            assert_eq!(
                status,
                json!({"lane":name,"market":"india","portfolioId":PORTFOLIO,
                "status":if enabled {"ready"} else {"disabled"},"enabled":enabled,"blockers":[],"version":3})
            );
            assert_eq!(http.received.lock().unwrap().len(), 3); // token + two GETs
        }
    }
}

#[tokio::test]
async fn every_start_mode_rejects_mismatched_portfolio_market_or_grant_before_claim() {
    for lane in [Lane::Planner, Lane::Executor] {
        for mode in ["--status", "--once", "loop"] {
            for failure in ["portfolio", "market", "grant", "role"] {
                let (name, role, access) = lane_config(lane);
                let http = mock::server_with_token(
                    token(json!({"appid":CLIENT,"roles":[role]})),
                    move |req| {
                        let (code, response) = if req.line.contains(&format!("/schedule/{name} ")) {
                            match failure {
                                "grant" => (404, json!({})),
                                "role" => (403, json!({})),
                                _ => (200, json!({"enabled":false,"status":"disabled"})),
                            }
                        } else {
                            let id = if failure == "portfolio" {
                                Uuid::from_u128(99)
                            } else {
                                PORTFOLIO
                            };
                            let market = if failure == "market" { "us" } else { "india" };
                            (
                                200,
                                if lane == Lane::Planner {
                                    json!({"portfolioId":id,"market":market})
                                } else {
                                    json!({"portfolio":{"id":id,"market":market}})
                                },
                            )
                        };
                        (code, String::new(), response.to_string())
                    },
                )
                .await;
                let mut api = ApiClient::mock(http.base.clone(), PORTFOLIO, access)
                    .with_schedule_identity_check();
                let result = tokio::time::timeout(
                    Duration::from_secs(3),
                    worker(&mut api, Market::India, lane, mode),
                )
                .await
                .expect("an invalid binding must fail startup, not enter the poll loop");
                assert!(result.is_err(), "{name} {mode} {failure}");
                let calls = http.received.lock().unwrap();
                assert_eq!(
                    calls.len(),
                    if matches!(failure, "role" | "grant") {
                        2
                    } else {
                        3
                    }
                );
                assert!(calls.iter().skip(1).all(|req| req.line.starts_with("GET ")));
            }
        }
    }
}

#[tokio::test]
async fn once_checks_binding_before_claim_and_never_finishes_a_wrong_lane_receipt() {
    let http = mock::server_with_token(
        token(json!({"appid":CLIENT,"roles":["Portfolio.Execute"]})),
        |req| {
            let body = if req.line.contains("/schedule/executor ") {
                json!({"enabled":true,"status":"ready"})
            } else if req.line.contains("/state ") {
                json!({"portfolio":{"id":PORTFOLIO,"market":"us"}})
            } else {
                json!({"job":{"portfolioId":PORTFOLIO,"jobId":Uuid::from_u128(71),"market":"us",
                "window":{"slot":"watchlist","session":"2026-11-27","dueAt":"2026-11-27T17:30:00Z",
                "expiresAt":"2026-11-27T17:35:00Z"}}})
            };
            (200, String::new(), body.to_string())
        },
    )
    .await;
    let mut api = ApiClient::mock(http.base.clone(), PORTFOLIO, Access::Execute)
        .with_schedule_identity_check();
    let error = worker(&mut api, Market::Us, Lane::Executor, "--once")
        .await
        .unwrap_err();
    assert!(error.to_string().contains("server claim does not match"));
    let calls = http.received.lock().unwrap();
    let prefix = format!("/api/portfolios/{PORTFOLIO}/agent/");
    assert_eq!(
        calls
            .iter()
            .skip(1)
            .map(|r| r.line.replace(&prefix, ""))
            .collect::<Vec<_>>(),
        [
            "GET schedule/executor HTTP/1.1",
            "GET state HTTP/1.1",
            "POST schedule/executor/claim HTTP/1.1"
        ]
    );
}

#[tokio::test]
async fn wrong_or_mixed_token_roles_and_wrong_clients_never_reach_the_api() {
    for lane in [Lane::Planner, Lane::Executor] {
        let (_, expected, _) = lane_config(lane);
        let other = if lane == Lane::Planner {
            "Portfolio.Execute"
        } else {
            "Portfolio.Plan"
        };
        for claims in [
            json!({"appid":CLIENT,"roles":[other]}),
            json!({"azp":CLIENT,"roles":[expected,other]}),
            json!({"azp":Uuid::from_u128(456),"roles":[expected]}),
            json!({"roles":[expected]}),
            json!({"appid":CLIENT}),
        ] {
            let http =
                mock::server_with_token(token(claims), |_| (500, String::new(), String::new()))
                    .await;
            let mut api = ApiClient::mock(http.base.clone(), PORTFOLIO, lane_config(lane).2)
                .with_schedule_identity_check();
            let error = worker(&mut api, Market::Us, lane, "--status")
                .await
                .unwrap_err();
            assert!(error.to_string().contains("dedicated schedule app role"));
            assert_eq!(http.received.lock().unwrap().len(), 1);
        }
    }
}
