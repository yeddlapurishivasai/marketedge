use super::*;
use chrono::NaiveDate;
use serde_json::Value;

impl ApiClient {
    pub(crate) fn is_chat_identity(&self) -> bool {
        matches!(self.credentials, Credentials::AcaPlanner(_)) && self.purpose == Purpose::General
    }

    pub(crate) async fn manual_paper_run(&self) -> Result<Value, ApiError> {
        const ACTION: &str = "manual-paper-run";
        if !self.is_chat_identity() {
            return Err(ApiError::Configuration("owner chat managed identity required"));
        }
        let token = self.bearer(reqwest::Method::POST, ACTION).await?;
        let response = self.schedule_guard(self.http.post(self.url(ACTION)).bearer_auth(token))
            .timeout(Duration::from_secs(85)).send().await.map_err(|_| ApiError::Transport(ACTION))?;
        let result: Value = json_body(response, ACTION, 128 * 1024).await?;
        match result["status"].as_str() {
            Some("processed" | "already_processed") if result["runId"].as_str().and_then(parse_uuid).is_some()
                && result["actions"].is_array() && result["revision"].as_i64().is_some_and(|r| r > 0) => Ok(result),
            Some("market_closed") if result["tradingWrites"] == 0 && result["portfolioId"] == serde_json::json!(self.portfolio) => Ok(result),
            _ => Err(ApiError::Body(ACTION)),
        }
    }

    pub(crate) async fn send_telegram_watchlist(&self, proposal: Option<Uuid>) -> Result<Value, ApiError> {
        self.post_watchlist(proposal, None).await
    }

    pub(crate) async fn notify_watchlist_run(&self, plan: Uuid, outcome: &str) -> Result<Value, ApiError> {
        self.post_watchlist(None, Some((plan, outcome))).await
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

    async fn post_watchlist(&self, proposal: Option<Uuid>, completed: Option<(Uuid, &str)>) -> Result<Value, ApiError> {
        let action = "telegram/watchlist";
        if !self.is_chat_identity() {
            return Err(ApiError::Configuration("owner chat managed identity required"));
        }
        let request_id = Uuid::new_v4();
        let mut body = serde_json::json!({"requestId":request_id,"proposalId":proposal});
        if let Some((id, status)) = completed {
            body["planId"] = serde_json::json!(id);
            body["runStatus"] = serde_json::json!(status);
        }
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
