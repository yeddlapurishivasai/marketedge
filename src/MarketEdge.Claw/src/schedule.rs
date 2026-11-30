//! One fixed portfolio, market, identity and job lane per process. No chat runtime.
use std::{env, error::Error, time::Duration};

use chrono::{DateTime, NaiveDate, TimeDelta, Utc};
use marketedge_swing_shadow::{Market, Slot};
use serde::Deserialize;
use uuid::Uuid;
pub(crate) mod embedded;

use crate::{
    auth::{Access, ApiClient, Purpose, parse_uuid},
    planner,
    runner::{ConnectedFeed, Invocation, run_once},
};

#[derive(Clone, Copy, PartialEq, Eq)]
enum Lane {
    Planner,
    Executor,
}

#[derive(Deserialize)]
struct Response {
    job: Option<Job>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Job {
    job_id: Uuid,
    portfolio_id: Uuid,
    market: Market,
    window: Window,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Window {
    session: NaiveDate,
    slot: String,
    due_at: DateTime<Utc>,
    expires_at: DateTime<Utc>,
}

trait Action {
    async fn dispatch(&self, api: &ApiClient, job: &Job) -> Result<(), &'static str>;
}

struct Direct(fn() -> DateTime<Utc>);
impl Action for Direct {
    async fn dispatch(&self, api: &ApiClient, job: &Job) -> Result<(), &'static str> {
        let day = job.window.session;
        if job.window.slot == "watchlist" {
            return planner::publish_scheduled(api, job.market, day)
                .await
                .map(|_| ())
                .map_err(|why| {
                    if why.contains("budget") || why.contains("reservation") {
                        "budget_blocked"
                    } else if why.contains("inference") || why.contains("FOUNDRY") {
                        "provider_unavailable"
                    } else {
                        "planner_blocked"
                    }
                });
        }
        let slot = if job.window.slot == "morning" {
            Slot::Morning
        } else {
            Slot::Afternoon
        };
        let result = run_once(
            api,
            &ConnectedFeed::from_env(),
            Invocation::Scheduled {
                expected_session: day,
                expected_slot: slot,
            },
            self.0,
        )
        .await
        .map_err(|why| {
            if why.contains("candle")
                || why.contains("quote")
                || why.contains("fallback")
                || why.contains("broker")
            {
                "market_data_unavailable"
            } else if why.contains("HTTP 401") || why.contains("HTTP 403") {
                "auth_unavailable"
            } else {
                "swing_blocked"
            }
        })?;
        match result["status"].as_str() {
            Some("processed" | "already_processed") => {
                if result["actions"].as_array().is_some_and(|rows| {
                    rows.iter().any(|r| {
                        matches!(
                            r["reason"].as_str(),
                            Some(
                                "no_fresh_holding_mark"
                                    | "risk_off_no_fresh_mark"
                                    | "no_fresh_entry_mark"
                            )
                        )
                    })
                }) {
                    // Some other actions can have committed; never retry the job.
                    Err("market_data_unavailable")
                } else {
                    Ok(())
                }
            }
            Some("market_closed") => Err("window_elapsed"),
            _ => Err("invalid_receipt"),
        }
    }
}

async fn poll(
    api: &mut ApiClient,
    market: Market,
    lane: Lane,
    action: &impl Action,
    clock: impl Fn() -> DateTime<Utc>,
) -> Result<(), Box<dyn Error>> {
    let response: Response = api.claim_schedule(market).await?;
    let Some(job) = response.job else {
        return Ok(());
    };
    if job.job_id.is_nil()
        || job.portfolio_id != api.portfolio()
        || job.market != market
        || !matches!(
            (lane, job.window.slot.as_str()),
            (Lane::Planner, "watchlist") | (Lane::Executor, "morning" | "afternoon")
        )
    {
        return Err("server claim does not match the fixed worker binding".into());
    }
    let now = clock();
    let error = if job.window.expires_at - job.window.due_at != TimeDelta::minutes(5)
        || now < job.window.due_at
        || now >= job.window.expires_at
    {
        Some("window_elapsed")
    } else {
        api.guard_job(Some(job.job_id));
        let remaining = (job.window.expires_at - now).to_std()?;
        let outcome = tokio::time::timeout(remaining, action.dispatch(api, &job)).await;
        api.guard_job(None);
        match outcome {
            Ok(r) => r.err(),
            Err(_) => Some("window_elapsed"),
        }
    };
    api.finish_schedule(job.job_id, error).await?;
    if let Some(reason) = error {
        return Err(reason.into());
    }
    Ok(())
}

pub(super) fn run(args: &[String]) -> Result<(), Box<dyn Error>> {
    let (lane, mode) = match args {
        [lane] => (lane.as_str(), "loop"),
        [lane, mode] if matches!(mode.as_str(), "--once" | "--status") => {
            (lane.as_str(), mode.as_str())
        }
        _ => return Err("expected planner|executor [--once|--status]".into()),
    };
    let (lane, access, key, forbidden): (_, _, _, &[&str]) = match lane {
        "planner" => (
            Lane::Planner,
            Access::Plan,
            "MARKETEDGE_PAPER_PLAN_CLIENT_ID",
            &[
                "MARKETEDGE_PAPER_EXEC_AUTH",
                "MARKETEDGE_PAPER_EXEC_CLIENT_ID",
                "MARKETEDGE_PAPER_EXEC_CLIENT_SECRET",
            ],
        ),
        "executor" => (
            Lane::Executor,
            Access::Execute,
            "MARKETEDGE_PAPER_EXEC_CLIENT_ID",
            &[
                "MARKETEDGE_PAPER_PLAN_AUTH",
                "MARKETEDGE_PAPER_PLAN_CLIENT_ID",
                "MARKETEDGE_PAPER_PLAN_CLIENT_SECRET",
                "MARKETEDGE_FOUNDRY_API_KEY",
            ],
        ),
        _ => return Err("unknown schedule lane".into()),
    };
    let market = match env::var("MARKETEDGE_PAPER_MARKET").as_deref() {
        Ok("india") => Market::India,
        Ok("us") => Market::Us,
        _ => return Err("fixed paper market required".into()),
    };
    if env::var(key).ok().and_then(|v| parse_uuid(&v)).is_none()
        || forbidden.iter().any(|key| env::var_os(key).is_some())
        || [
            "MARKETEDGE_PAPER_POSITIONS_AUTH",
            "MARKETEDGE_PAPER_POSITIONS_CLIENT_ID",
            "MARKETEDGE_PAPER_POSITIONS_CLIENT_SECRET",
        ]
        .iter()
        .any(|key| env::var_os(key).is_some())
    {
        return Err("bind only the chosen lane's dedicated credentials to this worker".into());
    }
    if mode != "--status" && env::var("MARKETEDGE_PAPER_SCHEDULE_WORKER").as_deref() != Ok("1") {
        return Err("scheduled dispatch requires MARKETEDGE_PAPER_SCHEDULE_WORKER=1".into());
    }
    let check = env::var_os("MARKETEDGE_PAPER_CLOUD_PREFLIGHT");
    if let Some(check) = &check {
        if mode != "--status" || !(check == "binding" || check == "ready") {
            return Err("cloud preflight only supports binding or ready with --status".into());
        }
        match lane {
            Lane::Planner => planner::check_provider_configuration()?,
            Lane::Executor => {
                let python = std::path::PathBuf::from(env::var("MARKETEDGE_CLAW_PYTHON")?);
                if !python.is_absolute() || !python.is_file() {
                    return Err("missing executor image Python environment".into());
                }
            }
        }
    }
    let purpose = if mode == "--status" {
        Purpose::ScheduleStatus
    } else {
        Purpose::ScheduleDispatch
    };
    let mut api = ApiClient::from_env_for(access, purpose)?;
    if let Some(status) = crate::runtime()?.block_on(worker(&mut api, market, lane, mode))? {
        println!("{status}");
        if check.as_deref() == Some(std::ffi::OsStr::new("ready")) && !ready(&status, lane) {
            return Err("owner schedule not ready for this lane; no claim attempted".into());
        }
    }
    Ok(())
}

fn ready(status: &serde_json::Value, lane: Lane) -> bool {
    status["enabled"] == true
        && status["status"] == "ready"
        && status["blockers"].as_array().is_some_and(Vec::is_empty)
        && matches!(
            (lane, status["next"]["slot"].as_str()),
            (Lane::Planner, Some("watchlist")) | (Lane::Executor, Some("morning" | "afternoon"))
        )
}

async fn worker(
    api: &mut ApiClient,
    market: Market,
    lane: Lane,
    mode: &str,
) -> Result<Option<serde_json::Value>, Box<dyn Error>> {
    // Fail startup (also in loop mode) before any claim or paid operation.
    let status = api.schedule_status(market).await?;
    if mode == "--status" {
        return Ok(Some(status));
    }
    if mode == "--once" && status["enabled"] == false {
        return Ok(None);
    }
    loop {
        let result = poll(api, market, lane, &Direct(Utc::now), Utc::now).await;
        if mode == "--once" {
            return result.map(|()| None);
        }
        if let Err(e) = result {
            eprintln!("scheduled paper worker: {e}");
        }
        tokio::time::sleep(Duration::from_secs(15)).await;
    }
}

#[cfg(test)]
mod binding_tests;

#[cfg(test)]
mod tests {
    use super::*;
    use crate::auth::mock;
    use serde_json::{Value, json};
    use std::cell::Cell;

    struct MockRunner(Cell<usize>);
    impl Action for MockRunner {
        async fn dispatch(&self, api: &ApiClient, _: &Job) -> Result<(), &'static str> {
            self.0.set(self.0.get() + 1);
            api.state::<Value>().await.map_err(|_| "api_unavailable")?;
            Ok(())
        }
    }

    #[test]
    fn guarded_workers_reach_budgeted_prepare_and_deterministic_tick_without_interactive_dispatch()
    {
        crate::runtime().unwrap().block_on(async {
                for lane in [Lane::Planner, Lane::Executor] {
                    let id = Uuid::from_u128(1);
                    let job = Uuid::from_u128(2);
                    let clock: fn() -> DateTime<Utc> = if lane == Lane::Planner {
                        || "2099-11-27T22:00:05Z".parse().unwrap()
                    } else { || "2099-11-27T15:00:05Z".parse().unwrap() };
                    let now: DateTime<Utc> = clock();
                    let due = now-TimeDelta::seconds(5);
                    let http = mock::server(move |req| {
                        let body = if req.line.contains("/claim ") {
                            json!({"job":{"portfolioId":id,"jobId":job,"market":"us","window":{
                                "slot":if lane==Lane::Planner{"watchlist"}else{"morning"},
                                "session":"2099-11-27","dueAt":due,"expiresAt":due+TimeDelta::minutes(5)}}})
                        } else if req.line.contains("/finish ") {
                            assert_eq!(serde_json::from_str::<Value>(&req.body).unwrap()["status"],"succeeded");
                            json!({})
                        } else {
                            assert!(req.headers.to_lowercase().contains(&format!("x-marketedge-schedule-job: {job}")));
                            if req.line.contains("/watchlist/reconcile?scheduledSession=2099-11-27 ") {
                                json!({"revision":2,"targetSession":"2099-11-30","expired":0,"invalidated":0})
                            } else if req.line.contains("/screen?scheduledSession=2099-11-27 ") {
                                json!({"schemaVersion":"marketedge.swing-shadow.v1","market":"us","snapshotId":"fixture",
                                    "portfolioId":id,"targetSession":"2099-11-30","prerequisitesReady":true,
                                    "session":{"date":"2099-11-30","open":"2099-11-30T14:30:00Z","close":"2099-11-30T21:00:00Z"},
                                    "acceptedPlan":{"planId":id,"tickers":[],"count":0,"revision":2,"targetSession":"2099-11-30","created":false}})
                            } else if req.line.contains("/state ") {
                                json!({"portfolio":{"id":id,"market":"us","strategy":"long_swing","archived":false},
                                    "session":{"date":"2099-11-27","open":"2099-11-27T14:30:00Z","close":"2099-11-27T21:00:00Z"},
                                    "positions":[],"watchlist":[],"regime":"unavailable","regimeCurrentForSession":false,"revision":2})
                            } else {
                                assert!(req.line.contains("/tick "));
                                let tick: Value = serde_json::from_str(&req.body).unwrap();
                                assert_eq!(tick["windowStart"],json!(due));
                                assert_eq!(tick["slot"],"morning");
                                json!({"status":"processed","runId":tick["requestId"],"revision":3,"session":"2099-11-27",
                                    "windowStart":due,"slot":"morning","actions":[]})
                            }
                        };
                        (200,String::new(),body.to_string())
                    }).await;
                    let mut api = ApiClient::mock(http.base.clone(),id,if lane==Lane::Planner {Access::Plan}else{Access::Execute});
                    poll(&mut api,Market::Us,lane,&Direct(clock),clock).await.unwrap();
                    assert_eq!(http.received.lock().unwrap().len(),5); // token + claim + 2 guarded operations + finish
                }
            });
    }

    #[test]
    fn no_chat_bounded_dispatch_restart_and_late_claim_with_synthetic_clock() {
        crate::runtime().unwrap().block_on(async {
            let id = Uuid::from_u128(1);
            let job = Uuid::from_u128(2);
            let late = Uuid::from_u128(3);
            let mut n = 0;
            let http = mock::server(move |req| {
                let reply = if req.line.contains("/schedule/executor/claim ") {
                    assert_eq!(serde_json::from_str::<Value>(&req.body).unwrap(), json!({"market":"us"}));
                    n += 1;
                    if n == 2 { json!({"job":null}) } else {
                        json!({"job":{"portfolioId":id,"jobId":if n==1{job}else{late},"market":"us",
                            "window":{"slot":"afternoon","session":"2026-11-27","dueAt":"2026-11-27T17:30:00Z",
                            "expiresAt":"2026-11-27T17:35:00Z"}}})
                    }
                } else if req.line.contains("/state ") {
                    assert!(req.headers.to_lowercase().contains(&format!("x-marketedge-schedule-job: {job}")));
                    json!({})
                } else {
                    assert!(req.line.contains("/schedule/executor/finish "));
                    assert!(!req.headers.to_lowercase().contains("x-marketedge-schedule-job"));
                    let body: Value = serde_json::from_str(&req.body).unwrap();
                    if body["jobId"] == json!(job) { assert_eq!(body["status"],"succeeded"); }
                    else {assert_eq!(body["errorCode"],"window_elapsed");}
                    json!({})
                };
                (200,String::new(),reply.to_string())
            }).await;
            let mock_runner = MockRunner(Cell::new(0));
            for (i,t) in ["17:30:08","17:30:09","17:35:00"].into_iter().enumerate() {
                let mut api = ApiClient::mock(http.base.clone(), id, Access::Execute);
                let now: DateTime<Utc> = format!("2026-11-27T{t}Z").parse().unwrap();
                let result = poll(&mut api, Market::Us, Lane::Executor, &mock_runner, || now).await;
                assert_eq!(result.is_err(),i == 2);
            }
            assert_eq!(mock_runner.0.get(),1);
        });
    }
}
