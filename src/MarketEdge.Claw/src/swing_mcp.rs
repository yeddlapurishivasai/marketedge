use std::{env, error::Error};

use rmcp::{
    ErrorData, RoleServer, ServerHandler, ServiceExt,
    model::{
        CallToolRequestParams, CallToolResponse, CallToolResult, ListToolsResult,
        PaginatedRequestParams, ServerCapabilities, ServerConfig, Tool, ToolAnnotations,
    },
    service::RequestContext,
    transport::stdio,
};
use serde_json::{Value, json};

use crate::{
    auth::{Access, ApiClient, parse_uuid},
    runner::{ConnectedFeed, Invocation, run_once},
};

const NAME: &str = "paper_run_swing";

struct Server {
    api: ApiClient,
    feed: ConnectedFeed,
}

pub(super) fn serve() -> Result<(), Box<dyn Error>> {
    if env::var("MARKETEDGE_PAPER_SWING_ACTIONS").as_deref() != Ok("1") {
        return Err("paper-swing-mcp requires MARKETEDGE_PAPER_SWING_ACTIONS=1".into());
    }
    if env::var("MARKETEDGE_PAPER_EXEC_CLIENT_ID")
        .ok()
        .and_then(|id| parse_uuid(&id))
        .is_none()
    {
        return Err("paper-swing-mcp requires a dedicated execution client ID".into());
    }
    let server = Server {
        api: ApiClient::from_env(Access::Execute)?,
        feed: ConnectedFeed::from_env(),
    };
    crate::runtime()?.block_on(async {
        server.serve(stdio()).await?.waiting().await?;
        Ok(())
    })
}

impl ServerHandler for Server {
    fn get_info(&self) -> ServerConfig {
        ServerConfig::new(ServerCapabilities::builder().enable_tools().build())
            .with_instructions("Run one deterministic Swing evaluation for the bound PAPER portfolio. Never broker execution. Manual runs require an explicit request; use scheduled mode for automation.")
    }

    async fn list_tools(
        &self,
        _: Option<PaginatedRequestParams>,
        _: RequestContext<RoleServer>,
    ) -> Result<ListToolsResult, ErrorData> {
        let schema = json!({"type":"object","properties":{
            "mode":{"type":"string","enum":["manual","scheduled"]},
            "expectedSession":{"type":"string","format":"date","pattern":"^[0-9]{4}-[0-9]{2}-[0-9]{2}$"},
            "expectedSlot":{"type":"string","enum":["morning","afternoon"]}},
            "required":["mode"],"additionalProperties":false,"oneOf":[
                {"properties":{"mode":{"const":"manual"}},"maxProperties":1},
                {"properties":{"mode":{"const":"scheduled"}},"required":["expectedSession","expectedSlot"]}]});
        Ok(ListToolsResult {
            tools: vec![Tool::new(NAME, "Evaluate the current completed five-minute candle. Scheduled mode accepts only verified monitor slots. The API applies risk gates, fresh-mark checks and existing-position protection.",
                schema.as_object().unwrap().clone()).with_annotations(ToolAnnotations::new().read_only(false).open_world(true))],
            ..Default::default()
        })
    }

    async fn call_tool(
        &self,
        request: CallToolRequestParams,
        _: RequestContext<RoleServer>,
    ) -> Result<CallToolResponse, ErrorData> {
        if request.name.as_ref() != NAME {
            return Err(ErrorData::invalid_params("unknown tool", None));
        }
        let invocation: Invocation = serde_json::from_value(Value::Object(
            request.arguments.unwrap_or_default(),
        ))
        .map_err(|_| ErrorData::invalid_params("manual accepts only mode; scheduled requires expectedSession (YYYY-MM-DD) and expectedSlot (morning or afternoon)", None))?;
        let result = match run_once(&self.api, &self.feed, invocation, chrono::Utc::now).await {
            Ok(receipt) => CallToolResult::structured(receipt),
            Err(error) => {
                CallToolResult::structured_error(json!({"status":"unavailable","reason":error}))
            }
        };
        Ok(result.into())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scheduled_requires_compare_only_guards_and_manual_accepts_no_other_fields() {
        for extra in [
            "ticker",
            "portfolioId",
            "market",
            "at",
            "quotes",
            "scope",
            "revision",
            "requestId",
        ] {
            assert!(
                serde_json::from_value::<Invocation>(json!({"mode":"manual",extra:0})).is_err()
            );
        }
        for value in [
            json!({}),
            json!({"mode":"execute"}),
            json!({"mode":null}),
            json!({"mode":"scheduled"}),
            json!({"mode":"manual","expectedSlot":"afternoon"}),
            json!({"mode":"scheduled","expectedSession":"2026-1-02","expectedSlot":"morning"}),
            json!({"mode":"scheduled","expectedSession":"2026-11-27","expectedSlot":"intraday"}),
        ] {
            assert!(serde_json::from_value::<Invocation>(value).is_err());
        }
        assert!(serde_json::from_value::<Invocation>(json!({"mode":"manual"})).is_ok());
        assert!(
            serde_json::from_value::<Invocation>(
                json!({"mode":"scheduled","expectedSession":"2026-11-27","expectedSlot":"morning"})
            )
            .is_ok()
        );
    }
}
