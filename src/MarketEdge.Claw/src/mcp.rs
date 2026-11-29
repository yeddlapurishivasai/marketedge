use std::error::Error;

use marketedge_swing_shadow::{Context, Selection, prompt, validate_reply};
use rmcp::{
    ErrorData, RoleServer, ServerHandler, ServiceExt,
    model::{
        CallToolRequestParams, CallToolResponse, CallToolResult, ContentBlock, ListToolsResult,
        PaginatedRequestParams, ServerCapabilities, ServerConfig, Tool, ToolAnnotations,
    },
    service::RequestContext,
    transport::stdio,
};
use serde_json::{Value, json};
use tokio::sync::Mutex;

use crate::{
    auth::{Access, ApiClient},
    runner::{ConnectedFeed, check_entries},
};

pub(crate) mod planning;
pub(super) mod positions;
use planning::PlanningContext;

const GET_PROMPT: &str = "swing_get_prompt";
const VALIDATE_REPLY: &str = "swing_validate_reply";
const GET_PAPER_CONTEXT: &str = "paper_get_context";
const SUBMIT_PAPER_PLAN: &str = "paper_submit_plan";
const CHECK_PAPER_ENTRIES: &str = "paper_check_entries";
const MAX_REPLY_BYTES: usize = 2_000_000;

struct SwingServer {
    context: Context,
    prompt: String,
}

pub(super) fn serve(context: Context) -> Result<(), Box<dyn Error>> {
    let prompt = prompt(&context)?;
    let server = SwingServer { context, prompt };
    crate::runtime()?.block_on(async {
        server.serve(stdio()).await?.waiting().await?;
        Ok(())
    })
}

fn tool(name: &'static str, description: &'static str, schema: Value) -> Tool {
    Tool::new(
        name,
        description,
        schema
            .as_object()
            .expect("tool schema is an object")
            .clone(),
    )
}

fn read_only_tool(name: &'static str, description: &'static str, schema: Value) -> Tool {
    tool(name, description, schema)
        .with_annotations(ToolAnnotations::new().read_only(true).open_world(false))
}

fn reply_schema() -> Value {
    json!({
        "type": "object",
        "properties": {
            "reply": {
                "type": "string",
                "maxLength": MAX_REPLY_BYTES,
                "description": "Raw selection JSON, without Markdown; at most 2,000,000 UTF-8 bytes."
            },
        },
        "required": ["reply"],
        "additionalProperties": false
    })
}

fn reply_arg(args: &serde_json::Map<String, Value>) -> Result<&str, ErrorData> {
    args.get("reply")
        .and_then(Value::as_str)
        .filter(|_| args.len() == 1)
        .ok_or_else(|| ErrorData::invalid_params("expected only a string 'reply' argument", None))
}

fn selection(reply: &str) -> Result<Selection, String> {
    if reply.len() > MAX_REPLY_BYTES {
        return Err(format!("reply exceeds {MAX_REPLY_BYTES} bytes"));
    }
    serde_json::from_str::<Selection>(reply)
        .map_err(|error| format!("invalid selection JSON: {error}"))
}

impl ServerHandler for SwingServer {
    fn get_info(&self) -> ServerConfig {
        ServerConfig::new(ServerCapabilities::builder().enable_tools().build())
            .with_instructions("Offline Long Swing planning against one startup snapshot.")
    }

    async fn list_tools(
        &self,
        _: Option<PaginatedRequestParams>,
        _: RequestContext<RoleServer>,
    ) -> Result<ListToolsResult, ErrorData> {
        Ok(ListToolsResult {
            tools: vec![
                read_only_tool(
                    GET_PROMPT,
                    "Return the generated model prompt, including portfolio context and eligible candidates.",
                    json!({"type": "object", "additionalProperties": false}),
                ),
                read_only_tool(
                    VALIDATE_REPLY,
                    "Check a model's raw JSON reply against the bound snapshot. Does not authorize execution.",
                    reply_schema(),
                ),
            ],
            ..Default::default()
        })
    }

    async fn call_tool(
        &self,
        request: CallToolRequestParams,
        _: RequestContext<RoleServer>,
    ) -> Result<CallToolResponse, ErrorData> {
        let args = request.arguments.unwrap_or_default();
        let result = match request.name.as_ref() {
            GET_PROMPT if args.is_empty() => {
                CallToolResult::success(vec![ContentBlock::text(self.prompt.clone())])
            }
            GET_PROMPT => return Err(ErrorData::invalid_params("expected no arguments", None)),
            VALIDATE_REPLY => {
                let reply = reply_arg(&args)?;
                let validation = selection(reply)
                    .and_then(|selection| validate_reply(&self.context, &selection));
                match validation {
                    Ok(()) => CallToolResult::structured(json!({
                        "valid": true,
                        "snapshotId": self.context.snapshot_id,
                        "portfolioId": self.context.portfolio_id,
                        "targetSession": self.context.session.date
                    })),
                    Err(reason) => CallToolResult::structured_error(json!({
                        "valid": false,
                        "reason": reason
                    })),
                }
            }

            _ => return Err(ErrorData::invalid_params("unknown tool", None)),
        };
        Ok(result.into())
    }
}

struct PaperServer {
    api: ApiClient,
    positions: Option<positions::PositionTool>,
    current: Mutex<Option<PlannerState>>,
}

enum PlannerState {
    Select(Box<Context>, Option<chrono::NaiveDate>),
    Completed {
        snapshot: String,
        plan: uuid::Uuid,
        target: chrono::NaiveDate,
        session: Option<chrono::NaiveDate>,
    },
}

pub(super) fn serve_paper() -> Result<(), Box<dyn Error>> {
    let server = PaperServer {
        api: ApiClient::from_env(Access::Plan)?,
        positions: positions::configured()?,
        current: Mutex::new(None),
    };
    crate::runtime()?.block_on(async {
        server.serve(stdio()).await?.waiting().await?;
        Ok(())
    })
}

impl PaperServer {
    async fn get_context(
        &self,
        args: serde_json::Map<String, Value>,
    ) -> Result<CallToolResult, String> {
        let mut current = self.current.lock().await;
        // Never allow a failed refresh to leave a previous snapshot armed.
        *current = None;
        let session =
            match (args.get("mode").and_then(Value::as_str), args.len()) {
                (None, 0) | (Some("manual"), 1) => None,
                (Some("scheduled"), 2) => Some(
                    args.get("expectedSession")
                        .and_then(Value::as_str)
                        .and_then(|s| s.parse::<chrono::NaiveDate>().ok().filter(|d| s.len() == 10 && d.to_string() == s))
                        .ok_or("scheduled mode requires expectedSession YYYY-MM-DD")?,
                ),
                _ => return Err(
                    "expected {} (manual), mode:manual, or mode:scheduled with expectedSession YYYY-MM-DD"
                        .into(),
                ),
            };
        let context = match self
            .api
            .context(session)
            .await
            .map_err(|error| error.to_string())?
        {
            PlanningContext::Prepared(prepared) => {
                prepared.check(self.api.portfolio())?;
                *current = Some(PlannerState::Completed {
                    snapshot: prepared.snapshot_id.clone(),
                    plan: prepared.accepted_plan.plan_id,
                    target: prepared.accepted_plan.target_session,
                    session,
                });
                return Ok(CallToolResult::structured(json!({
                    "market": prepared.market, "portfolioId": self.api.portfolio(), "snapshotId": prepared.snapshot_id,
                    "acceptedPlan": prepared.accepted_plan
                })));
            }
            PlanningContext::Select(context) => context,
        };
        if uuid::Uuid::try_parse(&context.portfolio_id).ok() != Some(self.api.portfolio()) {
            return Err("planning context does not match the configured portfolio".into());
        }
        if !context.prerequisites_ready {
            return Err("the next-session planning context is not available".into());
        }
        if context.session.open <= chrono::Utc::now() {
            return Err("the planning session has already opened".into());
        }
        let response = prompt(&context)?;
        *current = Some(PlannerState::Select(context, session));
        Ok(CallToolResult::success(vec![ContentBlock::text(response)]))
    }

    async fn submit(&self, reply: &str) -> Result<Value, String> {
        let selection = selection(reply)?;
        let mut current = self.current.lock().await;
        let (context, session) = match current.as_ref().ok_or("call paper_get_context first")? {
            PlannerState::Select(context, session) => (context, *session),
            PlannerState::Completed {
                snapshot,
                plan,
                target,
                session,
            } => {
                if selection.snapshot_id != *snapshot
                    || selection.target_session != *target
                    || uuid::Uuid::try_parse(&selection.portfolio_id).ok()
                        != Some(self.api.portfolio())
                {
                    return Err("call paper_get_context for a new snapshot".into());
                }
                // Retry a lost tool response with a fresh authenticated READ, never a second POST.
                let plan = *plan;
                let session = *session;
                *current = None;
                if let PlanningContext::Prepared(prepared) =
                    self.api.context(session).await.map_err(|e| e.to_string())?
                {
                    prepared.check(self.api.portfolio())?;
                    if prepared.accepted_plan.plan_id == plan
                        && prepared.accepted_plan.target_session == selection.target_session
                    {
                        *current = Some(PlannerState::Completed {
                            snapshot: selection.snapshot_id.clone(),
                            plan,
                            target: selection.target_session,
                            session,
                        });
                        return Ok(prepared
                            .accepted_plan
                            .result(self.api.portfolio(), &selection.snapshot_id));
                    }
                }
                return Err("plan changed; call paper_get_context again".into());
            }
        };
        if context.session.open <= chrono::Utc::now() {
            *current = None;
            return Err("the planning session has already opened".into());
        }
        validate_reply(context, &selection)?;
        if selection.watchlist.iter().any(|pick| {
            pick.max_quantity > i32::MAX as u32
                || [pick.confidence, pick.trigger, pick.max_entry]
                    .iter()
                    .any(|value| value.normalize().scale() > 6)
        }) {
            return Err("watchlist values exceed the PAPER API quantity or precision limit".into());
        }
        // A transport error may mean the server applied the plan. Require a fresh context
        // before any further submission rather than guessing at the result.
        *current = None;
        let receipt = self
            .api
            .plan(&selection, session)
            .await
            .map_err(|error| error.to_string())?;
        receipt.check(selection.target_session)?;
        *current = Some(PlannerState::Completed {
            snapshot: selection.snapshot_id.clone(),
            plan: receipt.plan_id,
            target: selection.target_session,
            session,
        });
        Ok(receipt.result(self.api.portfolio(), &selection.snapshot_id))
    }
}

impl ServerHandler for PaperServer {
    fn get_info(&self) -> ServerConfig {
        ServerConfig::new(ServerCapabilities::builder().enable_tools().build())
            .with_instructions(if self.positions.is_some() {
                "Plan the bound PAPER portfolio's watchlist using paper_get_context before paper_submit_plan. Use paper_position only for explicitly authorized actions and observations, not automatically when publishing a plan."
            } else {
                "Plan the bound PAPER portfolio's next-session watchlist only. Call paper_get_context before paper_submit_plan. No execution tools are available."
            })
    }

    async fn list_tools(
        &self,
        _: Option<PaginatedRequestParams>,
        _: RequestContext<RoleServer>,
    ) -> Result<ListToolsResult, ErrorData> {
        let mut tools = vec![
                tool(
                    GET_PAPER_CONTEXT,
                    "Scheduled jobs must pass mode scheduled and expectedSession YYYY-MM-DD (the intended closed exchange session). Manual reads may use {}. If acceptedPlan is returned, stop.",
                    json!({"type":"object","properties":{
                        "mode":{"type":"string","enum":["manual","scheduled"]},
                        "expectedSession":{"type":"string","format":"date","description":"Compare-only intended completed exchange session, scheduled mode only."}
                    },"additionalProperties":false,"oneOf":[
                        {"properties":{"mode":{"const":"manual"}},"not":{"required":["expectedSession"]}},
                        {"properties":{"mode":{"const":"scheduled"}},"required":["mode","expectedSession"]}
                    ]}),
                )
                .with_annotations(ToolAnnotations::new().read_only(true).open_world(true)),
                tool(
                    SUBMIT_PAPER_PLAN,
                    "Validate and submit only a next-session watchlist for the context returned by paper_get_context.",
                    reply_schema(),
                )
                .with_annotations(ToolAnnotations::new().read_only(false).open_world(true)),
            ];
        if let Some(positions) = &self.positions {
            tools.push(positions.definition());
        }
        Ok(ListToolsResult {
            tools,
            ..Default::default()
        })
    }

    async fn call_tool(
        &self,
        request: CallToolRequestParams,
        _: RequestContext<RoleServer>,
    ) -> Result<CallToolResponse, ErrorData> {
        let args = request.arguments.unwrap_or_default();
        let result = match request.name.as_ref() {
            GET_PAPER_CONTEXT => self.get_context(args).await,
            SUBMIT_PAPER_PLAN => self
                .submit(reply_arg(&args)?)
                .await
                .map(CallToolResult::structured),
            positions::NAME => {
                let position = self
                    .positions
                    .as_ref()
                    .ok_or_else(|| ErrorData::invalid_params("unknown tool", None))?;
                return position.call(Value::Object(args)).await.map(Into::into);
            }
            _ => return Err(ErrorData::invalid_params("unknown tool", None)),
        };
        Ok(result
            .unwrap_or_else(|reason| CallToolResult::structured_error(json!({"reason": reason})))
            .into())
    }
}

struct PaperEntryServer {
    api: ApiClient,
    feed: ConnectedFeed,
}

pub(super) fn serve_paper_entries() -> Result<(), Box<dyn Error>> {
    let server = PaperEntryServer {
        api: ApiClient::from_env(Access::Observe)?,
        feed: ConnectedFeed::from_env(),
    };
    crate::runtime()?.block_on(async {
        server.serve(stdio()).await?.waiting().await?;
        Ok(())
    })
}

impl ServerHandler for PaperEntryServer {
    fn get_info(&self) -> ServerConfig {
        ServerConfig::new(ServerCapabilities::builder().enable_tools().build())
            .with_instructions("Check the bound PAPER portfolio's published watchlist during a scheduled entry window. Observations do not authorize execution. No planning or execution tools are available.")
    }

    async fn list_tools(
        &self,
        _: Option<PaginatedRequestParams>,
        _: RequestContext<RoleServer>,
    ) -> Result<ListToolsResult, ErrorData> {
        Ok(ListToolsResult {
            tools: vec![
                tool(
                    CHECK_PAPER_ENTRIES,
                    "Read the current-session PAPER watchlist and check fresh quotes against planned entry bands during the scheduled slot. Does not evaluate risk or execute trades.",
                    json!({"type": "object", "additionalProperties": false}),
                )
                .with_annotations(ToolAnnotations::new().read_only(true).open_world(true)),
            ],
            ..Default::default()
        })
    }

    async fn call_tool(
        &self,
        request: CallToolRequestParams,
        _: RequestContext<RoleServer>,
    ) -> Result<CallToolResponse, ErrorData> {
        if request.name.as_ref() != CHECK_PAPER_ENTRIES {
            return Err(ErrorData::invalid_params("unknown tool", None));
        }
        if request.arguments.is_some_and(|args| !args.is_empty()) {
            return Err(ErrorData::invalid_params("expected no arguments", None));
        }
        let report = check_entries(&self.api, &self.feed, chrono::Utc::now).await;
        let result = if report.failed() {
            CallToolResult::structured_error(json!(report))
        } else {
            CallToolResult::structured(json!(report))
        };
        Ok(result.into())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::auth::mock;
    use uuid::Uuid;

    #[test]
    fn plan_requires_ready_bound_snapshot_and_posts_only_validated_selection() {
        crate::runtime().unwrap().block_on(async {
            let portfolio = Uuid::from_u128(4);
            let mut context: Value =
                serde_json::from_str(include_str!("../examples/india-context.json")).unwrap();
            context["portfolioId"] = json!(portfolio);
            context["session"] = json!({
                "date": "2099-11-27",
                "open": "2099-11-27T03:45:00Z",
                "close": "2099-11-27T10:00:00Z"
            });
            let mut pick: Value =
                serde_json::from_str(include_str!("../examples/india-selection.json")).unwrap();
            pick["portfolioId"] = json!(portfolio);
            pick["targetSession"] = json!("2099-11-27");
            let mut read_count = 0;
            let mut receipt = json!({
                "planId": Uuid::from_u128(8), "targetSession": "2099-11-27", "count": 1,
                "tickers": ["EXAMPLE"], "created": true, "revision": 2
            });
            let mock = mock::server(move |request| {
                let path = format!("/api/portfolios/{portfolio}/agent");
                if request.line == format!("GET {path}/context?scheduledSession=2099-11-26 HTTP/1.1") {
                    read_count += 1;
                    if read_count > 2 {
                        if read_count == 6 {
                            return (403, String::new(), String::new());
                        }
                        receipt["created"] = json!(false);
                        return (200, String::new(), json!({
                            "schemaVersion": context["schemaVersion"], "portfolioId": portfolio, "market": "india",
                            "prerequisitesReady": true, "session": context["session"], "snapshotId": "fresh",
                            "acceptedPlan": receipt
                        }).to_string());
                    }
                    context["prerequisitesReady"] = json!(read_count != 1);
                    (200, String::new(), context.to_string())
                } else {
                    assert_eq!(request.line, format!("POST {path}/plan?scheduledSession=2099-11-26 HTTP/1.1"));
                    (200, String::new(), receipt.to_string())
                }
            })
            .await;
            let server = PaperServer {
                api: ApiClient::mock(mock.base.clone(), portfolio, Access::Plan),
                positions: None,
                current: Mutex::new(None),
            };
            assert!(server.api.state::<Value>().await.is_err());
            assert!(server.submit(&pick.to_string()).await.is_err());
            let args = || json!({"mode":"scheduled","expectedSession":"2099-11-26"}).as_object().unwrap().clone();
            assert!(server.get_context(json!({"mode":"scheduled","expectedSession":"2099-1-2"}).as_object().unwrap().clone()).await.is_err());
            assert!(server.get_context(json!({"mode":"scheduled"}).as_object().unwrap().clone()).await.is_err());
            assert!(server.get_context(json!({"mode":"manual","now":"today"}).as_object().unwrap().clone()).await.is_err());
            assert!(server.get_context(args()).await.is_err());
            assert!(server.submit(&pick.to_string()).await.is_err());
            assert!(server.get_context(args()).await.unwrap().structured_content.is_none());
            let mut invalid = pick.clone();
            invalid["snapshotId"] = json!("stale");
            assert!(server.submit(&invalid.to_string()).await.is_err());
            let result = server.submit(&pick.to_string()).await.unwrap();
            assert_eq!(result["accepted"], true);
            assert_eq!(result["created"], true);
            let replay = server.submit(&pick.to_string()).await.unwrap();
            assert_eq!(replay["created"], false);
            assert_eq!(replay["planId"], result["planId"]);
            let fresh = server.get_context(args()).await.unwrap().structured_content.unwrap();
            assert_eq!(fresh["acceptedPlan"]["tickers"], json!(["EXAMPLE"]));
            assert!(server.submit(&pick.to_string()).await.is_err());
            pick["snapshotId"] = fresh["snapshotId"].clone();
            assert_eq!(server.submit(&pick.to_string()).await.unwrap()["created"], false);
            assert!(server.submit(&pick.to_string()).await.is_err()); // grant revoked on fresh GET
            assert!(server.submit(&pick.to_string()).await.is_err()); // failed refresh disarmed
            let calls = mock.received.lock().unwrap();
            assert_eq!(calls.len(), 8);
            let body: Value = serde_json::from_str(&calls[3].body).unwrap();
            assert_eq!(body["portfolioId"], json!(portfolio));
            assert_eq!(body["watchlist"][0]["trigger"], json!(100));
            assert_eq!(body["targetSession"], "2099-11-27");
        });
    }
}
