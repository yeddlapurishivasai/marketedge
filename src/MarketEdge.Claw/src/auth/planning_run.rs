use super::*;
use chrono::NaiveDate;
use serde_json::Value;
use crate::planner::RunSummary;

async fn paper_response(response: Response, portfolio: Uuid) -> Result<Value, ApiError> {
    const ACTION: &str = "manual-paper-run";
    let status = response.status();
    if !status.is_success() {
        #[derive(Deserialize)]
        struct Problem {
            title: String,
        }
        let expected: &[(&str, &str)] = match status {
            StatusCode::CONFLICT => &[
                ("relogin-required", "relogin-required"),
                ("broker-session-changed", "broker-session-changed"),
                ("No permitted fresh completed candles. No paper evaluation submitted.", "no_fresh_candles"),
                ("Native paper schedule changed or was disabled.", "native_schedule_changed"),
                ("Scheduled job is disabled, expired, changed, or not bound to this principal.", "schedule_fence_rejected"),
                ("Scheduled evaluation does not match the current candle.", "scheduled_candle_mismatch"),
                ("Evaluation window elapsed. No paper evaluation submitted.", "window_elapsed"),
                ("Session or evaluation window elapsed before the run completed.", "window_elapsed"),
                ("not-current-candle", "window_elapsed"),
            ],
            StatusCode::FORBIDDEN => &[("quote-permission-denied", "quote-permission-denied")],
            StatusCode::SERVICE_UNAVAILABLE => &[
                ("provider-unavailable", "provider-unavailable"),
                ("broker-not-configured", "broker-not-configured"),
                ("broker-credential-unavailable", "broker-credential-unavailable"),
                ("Yahoo five-minute candle unavailable.", "yahoo_candle_unavailable"),
                ("Yahoo five-minute candle could not be verified.", "yahoo_candle_unavailable"),
                ("Paper candle collection timed out. No evaluation submitted.", "candle_collection_timeout"),
            ],
            _ => &[],
        };
        let code = bounded_json::<Problem>(response, ACTION, 8 * 1024)
            .await
            .ok()
            .and_then(|problem| expected.iter().find(|(title, _)| *title == problem.title))
            .map(|(_, code)| *code);
        return Err(code.map_or(ApiError::Status(ACTION, status), |code| {
            ApiError::PaperProblem(status, code)
        }));
    }
    let result: Value = bounded_json(response, ACTION, 128 * 1024).await?;
    match result["status"].as_str() {
        Some("processed" | "already_processed") if result["runId"].as_str().and_then(parse_uuid).is_some()
            && result["actions"].is_array() && result["revision"].as_i64().is_some_and(|r| r > 0) => Ok(result),
        Some("market_closed") if result["tradingWrites"] == 0 && result["portfolioId"] == serde_json::json!(portfolio) => Ok(result),
        _ => Err(ApiError::Body(ACTION)),
    }
}

fn watchlist_request(
    request_id: Uuid,
    proposal: Option<Uuid>,
    completed: Option<(Uuid, &str, Option<&RunSummary>)>,
) -> Result<Value, ApiError> {
    let mut body = serde_json::json!({"requestId":request_id,"proposalId":proposal});
    if let Some((id, status, summary)) = completed {
        body["planId"] = serde_json::json!(id);
        body["runStatus"] = serde_json::json!(status);
        if let Some(summary) = summary {
            if !summary.is_valid() {
                return Err(ApiError::Configuration("invalid watchlist run summary"));
            }
            body["runSummary"] = serde_json::json!(summary);
        }
    }
    Ok(body)
}

#[cfg(test)]
mod run_summary_tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn only_completion_requests_include_ticker_only_summary() {
        let request = Uuid::from_u128(1);
        let plan = Uuid::from_u128(2);
        let proposal = Uuid::from_u128(3);
        for proposal in [None, Some(proposal)] {
            assert_eq!(watchlist_request(request, proposal, None).unwrap(),
                json!({"requestId":request,"proposalId":proposal}));
        }
        for selected in [json!(["A"]), json!([])] {
            let value = json!({"screenedCount":237,"shortlistedTickers":["A","B"],"selectedTickers":selected});
            let summary: RunSummary = serde_json::from_value(value.clone()).unwrap();
            for status in ["published", "updated", "no_new_picks"] {
                assert_eq!(watchlist_request(request, None, Some((plan, status, Some(&summary)))).unwrap(),
                    json!({"requestId":request,"proposalId":null,"planId":plan,"runStatus":status,"runSummary":value}));
            }
        }
        assert_eq!(watchlist_request(request, None, Some((plan, "already_published", None))).unwrap(),
            json!({"requestId":request,"proposalId":null,"planId":plan,"runStatus":"already_published"}));
        let empty = json!({"screenedCount":0,"shortlistedTickers":[],"selectedTickers":[]});
        let summary: RunSummary = serde_json::from_value(empty.clone()).unwrap();
        for status in ["no_new_picks", "already_published"] {
            assert_eq!(watchlist_request(request, None, Some((plan, status, Some(&summary)))).unwrap(),
                json!({"requestId":request,"proposalId":null,"planId":plan,"runStatus":status,"runSummary":empty}));
        }
        let measured = json!({"screenedCount":237,"shortlistedTickers":["A","B"],"selectedTickers":[]});
        let summary: RunSummary = serde_json::from_value(measured.clone()).unwrap();
        assert_eq!(watchlist_request(request, None, Some((plan, "already_published", Some(&summary)))).unwrap(),
            json!({"requestId":request,"proposalId":null,"planId":plan,"runStatus":"already_published","runSummary":measured}));
    }

    #[test]
    fn invalid_completion_metadata_is_not_silently_omitted() {
        let summary: RunSummary = serde_json::from_value(json!({
            "screenedCount":1,"shortlistedTickers":["A"],"selectedTickers":["UNLISTED"]
        })).unwrap();
        assert!(matches!(watchlist_request(Uuid::from_u128(1), None,
            Some((Uuid::from_u128(2), "published", Some(&summary)))),
            Err(ApiError::Configuration("invalid watchlist run summary"))));
    }
}

#[cfg(test)]
mod paper_run_tests {
    use super::*;
    use crate::auth::mock;
    use serde_json::json;

    #[tokio::test]
    async fn failures_preserve_only_status_matched_allowlisted_reasons() {
        let cases = [
            (409, json!({"title":"relogin-required","detail":"private-detail"}).to_string(), Some("relogin-required")),
            (409, json!({"title":"No permitted fresh completed candles. No paper evaluation submitted."}).to_string(), Some("no_fresh_candles")),
            (409, json!({"title":"Native paper schedule changed or was disabled."}).to_string(), Some("native_schedule_changed")),
            (403, json!({"title":"quote-permission-denied"}).to_string(), Some("quote-permission-denied")),
            (503, json!({"title":"broker-not-configured"}).to_string(), Some("broker-not-configured")),
            (503, json!({"title":"Yahoo five-minute candle unavailable."}).to_string(), Some("yahoo_candle_unavailable")),
            (503, json!({"title":"Paper candle collection timed out. No evaluation submitted."}).to_string(), Some("candle_collection_timeout")),
            (403, json!({"title":"relogin-required","detail":"private-detail"}).to_string(), None),
            (409, json!({"title":"private-detail","detail":"relogin-required"}).to_string(), None),
            (409, json!({"title":"RELOGIN-REQUIRED"}).to_string(), None),
            (503, "private-detail".into(), None),
            (409, json!({"title":"relogin-required","detail":"x".repeat(8192)}).to_string(), None),
            (401, "private-detail".into(), None),
            (302, "private-detail".into(), None),
        ];
        let mut responses = cases.clone().into_iter();
        let http = mock::server(move |_| {
            let (status, body, _) = responses.next().unwrap();
            (status, "Location: /must-not-follow\r\n".into(), body)
        }).await;
        let client = isolated_http().unwrap();
        for (status, _, reason) in &cases {
            let response = client.post(http.base.clone()).send().await.unwrap();
            let error = paper_response(response, Uuid::from_u128(42)).await.unwrap_err();
            assert!(error.to_string().contains(&format!("HTTP {status}")));
            assert!(!error.to_string().contains("private-detail"));
            match (error, reason) {
                (ApiError::PaperProblem(actual, code), Some(reason)) => {
                    assert_eq!(actual.as_u16(), *status);
                    assert_eq!(code, *reason);
                }
                (ApiError::Status("manual-paper-run", actual), None) => assert_eq!(actual.as_u16(), *status),
                (error, reason) => panic!("unexpected diagnostic {error} for {reason:?}"),
            }
        }
        assert_eq!(http.received.lock().unwrap().len(), cases.len());
    }

    #[tokio::test]
    async fn success_still_requires_a_verified_receipt_or_bound_closed_market() {
        let portfolio = Uuid::from_u128(42);
        let receipt = json!({"status":"processed","runId":Uuid::from_u128(1),"actions":[],"revision":2});
        let mut replay = receipt.clone();
        replay["status"] = json!("already_processed");
        let cases = [
            (receipt, true),
            (replay, true),
            (json!({"status":"market_closed","portfolioId":portfolio,"tradingWrites":0}), true),
            (json!({"status":"market_closed","portfolioId":Uuid::from_u128(99),"tradingWrites":0}), false),
            (json!({"status":"market_closed","portfolioId":portfolio,"tradingWrites":1}), false),
            (json!({"status":"processed","runId":Uuid::nil(),"actions":[],"revision":2}), false),
            (json!({"status":"processed","runId":Uuid::from_u128(1),"actions":[],"revision":0}), false),
            (json!({"status":"processed","runId":Uuid::from_u128(1),"revision":2}), false),
        ];
        let mut responses = cases.clone().into_iter();
        let http = mock::server(move |_| (200, String::new(), responses.next().unwrap().0.to_string())).await;
        let client = isolated_http().unwrap();
        for (_, valid) in cases {
            let response = client.post(http.base.clone()).send().await.unwrap();
            assert_eq!(paper_response(response, portfolio).await.is_ok(), valid);
        }
    }
}

impl ApiClient {
    pub(crate) fn is_chat_identity(&self) -> bool {
        matches!(self.credentials, Credentials::AcaPlanner(_)) && self.purpose == Purpose::General
    }

    pub(crate) async fn manual_paper_run(&self) -> Result<Value, ApiError> {
        self.paper_run(None).await
    }

    pub(crate) async fn native_paper_run(&self, version: i32) -> Result<Value, ApiError> {
        if version < 1 {
            return Err(ApiError::Configuration("verified native schedule version required"));
        }
        self.paper_run(Some(version)).await
    }

    async fn paper_run(&self, native_version: Option<i32>) -> Result<Value, ApiError> {
        const ACTION: &str = "manual-paper-run";
        if !self.is_chat_identity() {
            return Err(ApiError::Configuration("owner chat managed identity required"));
        }
        let token = self.bearer(reqwest::Method::POST, ACTION).await?;
        let request = self.schedule_guard(self.http.post(self.url(ACTION)).bearer_auth(token));
        let request = if let Some(version) = native_version {
            request.header("X-MarketEdge-Native-Schedule-Version", version.to_string())
        } else { request };
        let response = request.timeout(Duration::from_secs(85)).send().await.map_err(|_| ApiError::Transport(ACTION))?;
        paper_response(response, self.portfolio).await
    }

    pub(crate) async fn send_telegram_watchlist(&self, proposal: Option<Uuid>) -> Result<Value, ApiError> {
        self.post_watchlist(proposal, None).await
    }

    pub(crate) async fn notify_watchlist_run(&self, plan: Uuid, outcome: &str, summary: Option<&RunSummary>) -> Result<Value, ApiError> {
        self.post_watchlist(None, Some((plan, outcome, summary))).await
    }

    pub(crate) fn embedded_market(market: marketedge_swing_shadow::Market) -> Result<Self, ApiError> {
        let mut api = Self::from_env(Access::Plan)?;
        if !api.is_chat_identity() { return Err(ApiError::Configuration("embedded scheduler identity")); }
        api.portfolio = match market {
            marketedge_swing_shadow::Market::India => uuid::uuid!("0cc8d4e0-b32f-4008-a30c-49e0920f3e62"),
            marketedge_swing_shadow::Market::Us => uuid::uuid!("e415ea48-a5ab-4759-a004-95be7bfe63c8"),
        };
        Ok(api)
    }

    pub(crate) async fn embedded_status(&self) -> Result<Value, ApiError> {
        self.get("claw-schedule").await
    }

    pub(crate) async fn next_telegram(&self, listener: Uuid) -> Result<Value, ApiError> {
        let route = "telegram/inbox";
        json_body(self.post_response(route,&serde_json::json!({"listenerId":listener})).await?,route,16384).await
    }

    pub(crate) async fn reply_telegram(&self, receipt: Uuid, text: &str) -> Result<(), ApiError> {
        let route = "telegram/reply";
        status(&self.post_response(route,&serde_json::json!({"receipt":receipt,"text":text})).await?,route)
    }

    pub(crate) async fn embedded_claim<T: DeserializeOwned>(&self, plan: bool, market: marketedge_swing_shadow::Market) -> Result<T, ApiError> {
        let route = if plan { "claw-schedule/watchlist/claim" } else { "claw-schedule/paper/claim" };
        json_body(self.post_response(route, &serde_json::json!({"market":market})).await?, route, 2048).await
    }

    pub(crate) async fn embedded_finish(&self, plan: bool, id: Uuid, error: Option<&str>) -> Result<(), ApiError> {
        let route = if plan { "claw-schedule/watchlist/finish" } else { "claw-schedule/paper/finish" };
        status(&self.post_response(route, &serde_json::json!({"jobId":id,"status":if error.is_none() {"succeeded"} else {"failed"},"errorCode":error})).await?, route)
    }

    async fn post_watchlist(&self, proposal: Option<Uuid>, completed: Option<(Uuid, &str, Option<&RunSummary>)>) -> Result<Value, ApiError> {
        let action = "telegram/watchlist";
        if !self.is_chat_identity() {
            return Err(ApiError::Configuration("owner chat managed identity required"));
        }
        let request_id = Uuid::new_v4();
        let body = watchlist_request(request_id, proposal, completed)?;
        let response = self.post_response(action, &body).await?;
        let result: Value = json_body(response, action, 2048).await?;
        if result["requestId"] != serde_json::json!(request_id) || result["portfolioId"] != serde_json::json!(self.portfolio) ||
            result["source"] != if proposal.is_some() { "preview" } else { "current" } ||
            !result["count"].as_u64().is_some_and(|n| n <= 100) {
            return Err(ApiError::Body(action));
        }
        Ok(serde_json::json!({"sent":true,"requestId":request_id,"source":result["source"],"count":result["count"],
            "session":result["session"].as_str().and_then(|s| s.parse::<NaiveDate>().ok()).ok_or(ApiError::Body(action))?}))
    }

    fn planner_only(&self) -> Result<(), ApiError> {
        if matches!(self.access, Access::Plan) {
            Ok(())
        } else {
            Err(ApiError::Configuration("planning credential required"))
        }
    }

    fn review_only(&self) -> Result<(), ApiError> {
        self.planner_only()?;
        if self.schedule_job.is_some() || self.watchlist_run.is_none_or(|id| id.is_nil()) {
            return Err(ApiError::Configuration("native watchlist invocation required"));
        }
        if self.is_chat_identity() {
            return Ok(());
        }
        #[cfg(test)]
        if self.base.host_str() == Some("127.0.0.1")
            && matches!(&self.credentials, Credentials::Secret { client_id, secret, .. }
                if *client_id == Uuid::from_u128(123) && secret == "mock-secret")
        {
            return Ok(());
        }
        Err(ApiError::Configuration("owner chat managed identity required"))
    }

    pub(crate) async fn review_get(&self) -> Result<Value, ApiError> {
        self.review_only()?;
        self.get("watchlist-review/screen").await
    }

    pub(crate) async fn review_post(&self, action: &'static str, body: &Value) -> Result<Value, ApiError> {
        self.review_only()?;
        if !matches!(action, "watchlist-review/reserve" | "watchlist-review/context" | "watchlist-review/submit") {
            return Err(ApiError::Configuration("not a watchlist review route"));
        }
        json_body(self.post_response(action, body).await?, action, RESPONSE_BYTES).await
    }

    pub(crate) async fn screen(&self, day: Option<NaiveDate>) -> Result<Value, ApiError> {
        self.planner_only()?;
        self.get_with_session("screen", day).await
    }

    pub(crate) async fn telegram_settings(&self) -> Result<Value, ApiError> {
        self.planner_only()?;
        let action = "telegram/settings";
        json_body(
            self.get_response(action, self.url(action)).await?,
            action,
            4096,
        )
        .await
    }

    pub(crate) async fn preview_screen(&self) -> Result<Value, ApiError> {
        self.planner_only()?;
        self.get("preview/screen").await
    }

    pub(crate) async fn preview_reserve(&self, body: &Value) -> Result<Value, ApiError> {
        self.preview_post("preview/reserve", body).await
    }

    pub(crate) async fn preview_finalists(&self, body: &Value) -> Result<Value, ApiError> {
        self.preview_post("preview/finalists", body).await
    }

    pub(crate) async fn save_proposal(&self, body: &Value) -> Result<Value, ApiError> {
        self.preview_post("preview/save", body).await
    }

    pub(crate) async fn approve_proposal(
        &self,
        id: Uuid,
        tickers: &[String],
    ) -> Result<Value, ApiError> {
        self.planner_only()?;
        let mut url = self.url("preview");
        url.path_segments_mut()
            .expect("fixed HTTP origin")
            .push(&id.to_string())
            .push("add");
        let action = "preview/add";
        json_body(
            self.post_at(action, url, Some(&serde_json::json!({"tickers":tickers})))
                .await?,
            action,
            RESPONSE_BYTES,
        )
        .await
    }

    async fn preview_post(&self, action: &'static str, body: &Value) -> Result<Value, ApiError> {
        self.planner_only()?;
        json_body(
            self.post_response(action, body).await?,
            action,
            RESPONSE_BYTES,
        )
        .await
    }

    pub(crate) async fn reconcile_planning(
        &self,
        day: Option<NaiveDate>,
    ) -> Result<Value, ApiError> {
        self.planner_only()?;
        let action = "watchlist/reconcile";
        json_body(
            self.post_optional_body(action, None::<&()>, day).await?,
            action,
            RESPONSE_BYTES,
        )
        .await
    }

    pub(crate) async fn planning_post(
        &self,
        action: &'static str,
        day: Option<NaiveDate>,
        body: &impl serde::Serialize,
    ) -> Result<Value, ApiError> {
        self.planner_only()?;
        if !matches!(action, "screen/reserve" | "finalists" | "finalists/submit") {
            return Err(ApiError::Configuration("not a planning route"));
        }
        json_body(
            self.post_with_session(action, body, day).await?,
            action,
            RESPONSE_BYTES,
        )
        .await
    }
}
