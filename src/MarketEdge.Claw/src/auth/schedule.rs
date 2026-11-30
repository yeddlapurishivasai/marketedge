use super::*;
use marketedge_swing_shadow::Market;
use serde_json::{Value, json};

#[derive(Deserialize)]
struct ScheduleIdentity {
    appid: Option<Uuid>,
    azp: Option<Uuid>,
    roles: Vec<String>,
    tid: Option<Uuid>,
    oid: Option<Uuid>,
    aud: Option<String>,
}

#[derive(Deserialize)]
struct PortfolioBinding {
    #[serde(alias = "portfolioId")]
    id: Uuid,
    market: Market,
}

impl ApiClient {
    #[cfg(test)]
    pub(crate) fn with_schedule_identity_check(mut self) -> Self {
        self.purpose = Purpose::ScheduleDispatch;
        self
    }

    // A rejection-only check on every token acquisition, not an authorization
    // decision: the API still authenticates the token and checks its portfolio grant.
    pub(super) fn check_schedule_identity(&self, bearer: &str) -> Result<(), ApiError> {
        let invalid =
            || ApiError::Configuration("a dedicated schedule app role and client ID are required");
        let role = match self.access {
            Access::Plan => "Portfolio.Plan",
            Access::Execute => "Portfolio.Execute",
            _ => return Err(invalid()),
        };
        let claims: ScheduleIdentity = jwt_claims(bearer).ok_or_else(invalid)?;
        let expected = match &self.credentials {
            Credentials::Secret { client_id, .. }
            | Credentials::ManagedIdentity {
                client_id: Some(client_id),
            } => *client_id,
            Credentials::AcaFederated(f) => {
                f.check_api_identity(claims.tid, claims.oid, claims.aud.as_deref())?;
                f.app_client()
            }
            _ => return Err(invalid()),
        };
        if claims.roles.as_slice() != [role]
            || claims.appid.or(claims.azp) != Some(expected)
            || claims.azp.is_some_and(|id| id != expected)
        {
            return Err(invalid());
        }
        Ok(())
    }

    pub(crate) fn guard_job(&mut self, job: Option<Uuid>) {
        self.schedule_job = job;
    }

    pub(super) fn schedule_guard(
        &self,
        request: reqwest::RequestBuilder,
    ) -> reqwest::RequestBuilder {
        match self.schedule_job {
            Some(id) => request.header("X-MarketEdge-Schedule-Job", id.to_string()),
            None => match self.watchlist_run {
                Some(id) => request.header("X-MarketEdge-Watchlist-Run", id.to_string()),
                None => request,
            },
        }
    }

    fn schedule_routes(&self) -> Result<[&'static str; 3], ApiError> {
        match self.access {
            Access::Plan => Ok([
                "schedule/planner",
                "schedule/planner/claim",
                "schedule/planner/finish",
            ]),
            Access::Execute => Ok([
                "schedule/executor",
                "schedule/executor/claim",
                "schedule/executor/finish",
            ]),
            _ => Err(ApiError::Configuration(
                "bound schedule credential required",
            )),
        }
    }

    pub(crate) async fn schedule_status(&self, market: Market) -> Result<Value, ApiError> {
        let route = self.schedule_routes()?[0];
        let mut status: Value = self.get(route).await?;
        if status["enabled"].as_bool().is_none() || status["status"].as_str().is_none() {
            return Err(ApiError::Body(route));
        }
        // The schedule view has no market or portfolio ID, including when disabled.
        // Obtain the immutable binding from an existing read with the same credential.
        let (lane, binding): (_, PortfolioBinding) = match self.access {
            Access::Plan => {
                let mut url = self.url("calendar");
                let day = chrono::Utc::now().date_naive().to_string();
                url.query_pairs_mut()
                    .append_pair("from", &day)
                    .append_pair("through", &day);
                (
                    "planner",
                    json_body(self.get_response("calendar", url).await?, "calendar", 8192).await?,
                )
            }
            Access::Execute => {
                #[derive(Deserialize)]
                struct State {
                    portfolio: PortfolioBinding,
                }
                ("executor", self.state::<State>().await?.portfolio)
            }
            _ => unreachable!("checked by schedule_routes"),
        };
        if binding.id != self.portfolio || binding.market != market {
            return Err(ApiError::Configuration(
                "schedule portfolio/market binding mismatch",
            ));
        }
        status["portfolioId"] = json!(binding.id);
        status["market"] = json!(binding.market);
        status["lane"] = json!(lane);
        Ok(status)
    }

    pub(crate) async fn claim_schedule<T: DeserializeOwned>(
        &self,
        market: marketedge_swing_shadow::Market,
    ) -> Result<T, ApiError> {
        let path = self.schedule_routes()?[1];
        json_body(
            self.post_response(path, &json!({"market":market})).await?,
            path,
            8192,
        )
        .await
    }

    pub(crate) async fn finish_schedule(
        &self,
        id: Uuid,
        error: Option<&str>,
    ) -> Result<(), ApiError> {
        let path = self.schedule_routes()?[2];
        status(
            &self
                .post_response(
                    path,
                    &json!({"jobId":id, "status":if error.is_none() {"succeeded"} else {"failed"},
            "errorCode":error}),
                )
                .await?,
            path,
        )
    }
}
