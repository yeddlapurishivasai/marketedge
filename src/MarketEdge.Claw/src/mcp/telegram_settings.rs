use super::*;
use serde::{Deserialize, Serialize};
use uuid::Uuid;

const NAME: &str = "telegram_get_settings";

/// This process can describe exactly one route. It has neither the Telegram credential
/// nor a send/receive tool, even if it is attached to a conversational agent.
struct SettingsServer {
    api: ApiClient,
    market: Market,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Route {
    portfolio_id: Uuid,
    market: Market,
    agent_alias: String,
    enabled: bool,
    revision: i32,
    chat_id: Option<i64>,
    topic_id: Option<i32>,
}

impl SettingsServer {
    async fn read(&self) -> Result<CallToolResult, String> {
        let raw = self
            .api
            .telegram_settings()
            .await
            .map_err(|e| e.to_string())?;
        let invalid = "invalid Telegram settings for the bound portfolio";
        // Never echo a raw body or a serde error: either might quote an unexpected secret.
        let r: Route = serde_json::from_value(raw).map_err(|_| invalid)?;
        let alias = match self.market {
            Market::India => "india_swing",
            Market::Us => "us_swing",
        };
        if r.portfolio_id != self.api.portfolio()
            || r.market != self.market
            || r.agent_alias != alias
            || r.revision < 0
            || (r.enabled
                && (r.revision == 0
                    || !r
                        .chat_id
                        .is_some_and(|c| (-(1_i64 << 52) + 1..0).contains(&c))
                    || r.topic_id.is_none_or(|t| t < 2)))
            || (!r.enabled && (r.chat_id.is_some() || r.topic_id.is_some()))
        {
            return Err(invalid.into());
        }
        Ok(CallToolResult::structured(json!(r)))
    }
}

pub(crate) fn serve() -> Result<(), Box<dyn Error>> {
    let market = match std::env::var("MARKETEDGE_PAPER_MARKET").as_deref() {
        Ok("india") => Market::India,
        Ok("us") => Market::Us,
        _ => return Err("paper-telegram-settings-mcp requires a bound india or us market".into()),
    };
    let server = SettingsServer {
        api: ApiClient::from_env(Access::Plan)?,
        market,
    };
    crate::runtime()?.block_on(async {
        server.serve(stdio()).await?.waiting().await?;
        Ok(())
    })
}

impl ServerHandler for SettingsServer {
    fn get_info(&self) -> ServerConfig {
        ServerConfig::new(ServerCapabilities::builder().enable_tools().build())
            .with_instructions("Read current Telegram routing settings for this portfolio only. No sending, secrets, planning or trading.")
    }

    async fn list_tools(
        &self,
        _: Option<PaginatedRequestParams>,
        _: RequestContext<RoleServer>,
    ) -> Result<ListToolsResult, ErrorData> {
        Ok(ListToolsResult {
            tools: vec![tool(NAME, "Get fresh, nonsecret Telegram settings for the bound portfolio. Never supply a chat, topic or portfolio ID.",
                json!({"type":"object","properties":{},"additionalProperties":false}))
                .with_annotations(ToolAnnotations::new().read_only(true).open_world(true))],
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
        if request.arguments.is_some_and(|args| !args.is_empty()) {
            return Err(ErrorData::invalid_params(
                "expected {} and no routing overrides",
                None,
            ));
        }
        let result = self
            .read()
            .await
            .unwrap_or_else(|reason| CallToolResult::structured_error(json!({"reason":reason})));
        Ok(result.into())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::auth::mock;

    #[tokio::test]
    async fn route_is_read_afresh_for_bound_portfolio_and_does_not_leak_secrets_or_stale_destinations()
     {
        let id = Uuid::from_u128(42);
        let enabled = json!({"portfolioId":id, "market":"india", "agentAlias":"india_swing",
                "enabled":true, "revision":1, "chatId":-100212, "topicId":17});
        let disabled = json!({"portfolioId":id, "market":"india", "agentAlias":"india_swing",
                "enabled":false, "revision":2, "chatId":null, "topicId":null});
        let mut contaminated = enabled.clone();
        contaminated["botToken"] = json!("private-fixture");
        let mut stale = enabled.clone();
        stale["enabled"] = json!(false);
        let mut foreign = enabled.clone();
        foreign["portfolioId"] = json!(Uuid::from_u128(9));
        let mut other_agent = enabled.clone();
        other_agent["agentAlias"] = json!("us_swing");
        let mut replies = [
            enabled.clone(),
            disabled.clone(),
            contaminated,
            stale,
            foreign,
            other_agent,
        ]
        .into_iter();
        let http = mock::server(move |req| {
            assert_eq!(
                req.line,
                format!("GET /api/portfolios/{id}/agent/telegram/settings HTTP/1.1")
            );
            (200, String::new(), replies.next().unwrap().to_string())
        })
        .await;
        let tool = SettingsServer {
            api: ApiClient::mock(http.base.clone(), id, Access::Plan),
            market: Market::India,
        };
        assert_eq!(
            tool.read().await.unwrap().structured_content.unwrap(),
            enabled
        );
        assert_eq!(
            tool.read().await.unwrap().structured_content.unwrap(),
            disabled
        );
        for _ in 0..4 {
            assert_eq!(
                tool.read().await.unwrap_err(),
                "invalid Telegram settings for the bound portfolio"
            );
        }
        assert_eq!(http.received.lock().unwrap().len(), 7); // token + six GETs, no sends
    }

    #[tokio::test]
    async fn execution_credentials_cannot_read_the_planner_settings() {
        let http = mock::server(|_| panic!("unexpected network call")).await;
        for access in [Access::Observe, Access::Execute, Access::Positions] {
            assert!(
                ApiClient::mock(http.base.clone(), Uuid::from_u128(42), access)
                    .telegram_settings()
                    .await
                    .is_err()
            );
        }
        assert!(http.received.lock().unwrap().is_empty());
    }
}
