use super::*;
use chrono::NaiveDate;
use serde_json::Value;

impl ApiClient {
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
