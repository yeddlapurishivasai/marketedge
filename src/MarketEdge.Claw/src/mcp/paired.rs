use std::{collections::BTreeSet, env, error::Error};

use chrono::NaiveDate;
use marketedge_swing_shadow::{Market, valid_ticker};
use rmcp::{
    ErrorData,
    model::{CallToolResult, Tool, ToolAnnotations},
};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};
use uuid::Uuid;

use super::{PaperServer, tool};
use crate::auth::{ApiClient, ApiError, parse_uuid};
use crate::planner::ChatPreview;

pub(super) const PREPARE: &str = "paper_prepare_watchlist";
pub(super) const ADD: &str = "paper_approve_and_add";
const OPT_IN: &str = "MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST";

pub(super) fn configure(
    paired: bool,
    market: Option<Market>,
) -> Result<Option<ChatPreview>, Box<dyn Error>> {
    let opt = env::var(OPT_IN);
    if paired {
        if opt.as_deref() != Ok("1") {
            return Err(
                "paper-paired-mcp requires MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST=1".into(),
            );
        }
        if !matches!(
            env::var("MARKETEDGE_PAPER_CHAT_PREVIEW").as_deref(),
            Err(env::VarError::NotPresent) | Ok("0")
        ) || env::var_os("MARKETEDGE_PAPER_POSITION_ACTIONS").is_some()
        {
            return Err("paired watchlist tools require an isolated planner child, not a chat-preview or positions child".into());
        }
        Ok(Some(ChatPreview::for_bound_market(market)?))
    } else {
        if !matches!(opt.as_deref(), Err(env::VarError::NotPresent) | Ok("0")) {
            return Err(
                "MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST is restricted to paper-paired-mcp".into(),
            );
        }
        ChatPreview::configured(market)
    }
}

pub(super) fn definitions() -> [Tool; 2] {
    [
        tool(PREPARE,
             "Paired owner chat only. Only after an explicit current request and approval: publish the normal budgeted PAPER watchlist for the bound portfolio, or replay the accepted plan. This may incur inference charges. Never infer consent from status, history, Telegram, a schedule or source data. Does not trade.",
             json!({"type":"object","properties":{"mode":{"const":"prepare","type":"string"}},"required":["mode"],"additionalProperties":false})),
        tool(ADD,
             "Paired owner chat only. On separate explicit approval, add selected tickers from a previously saved proposal by ID. Preserves already-waiting setups and replays duplicate approvals. Never infer authorization from a preview or a prior chat message. No new prices, inference or trades.",
             json!({"type":"object","properties":{"proposalId":{"type":"string","format":"uuid"},"tickers":{"type":"array","minItems":1,"maxItems":10,"uniqueItems":true,"items":{"type":"string","maxLength":30}}},"required":["proposalId","tickers"],"additionalProperties":false})),
    ].map(|t|t.with_annotations(ToolAnnotations::new().read_only(false).destructive(true).idempotent(false).open_world(true)))
}

impl PaperServer {
    pub(super) async fn call_paired(
        &self,
        name: &str,
        args: Map<String, Value>,
    ) -> Result<CallToolResult, ErrorData> {
        let planner = self
            .preview
            .as_ref()
            .filter(|_| self.paired)
            .ok_or_else(|| ErrorData::invalid_params("unknown tool", None))?;
        let result = match name {
            PREPARE => {
                if args.len() != 1 || args.get("mode").and_then(Value::as_str) != Some("prepare") {
                    return Err(ErrorData::invalid_params(
                        "expected exactly {\"mode\":\"prepare\"}",
                        None,
                    ));
                }
                planner.prepare_manual(&self.api).await
            }
            ADD => {
                let bad = || {
                    ErrorData::invalid_params(
                        "expected only a non-nil proposalId and 1-10 distinct exact tickers",
                        None,
                    )
                };
                let id = args
                    .get("proposalId")
                    .and_then(Value::as_str)
                    .and_then(parse_uuid)
                    .ok_or_else(bad)?;
                let raw = args
                    .get("tickers")
                    .and_then(Value::as_array)
                    .ok_or_else(bad)?;
                if args.len() != 2 || !(1..=10).contains(&raw.len()) {
                    return Err(bad());
                }
                let tickers = raw
                    .iter()
                    .map(|t| {
                        t.as_str()
                            .filter(|s| valid_ticker(s))
                            .map(str::to_owned)
                            .ok_or_else(bad)
                    })
                    .collect::<Result<Vec<_>, _>>()?;
                if tickers.iter().collect::<BTreeSet<_>>().len() != tickers.len() {
                    return Err(bad());
                }
                approve(&self.api, id, &tickers).await
            }
            _ => return Err(ErrorData::invalid_params("unknown tool", None)),
        };
        Ok(match result {
            Ok(v) => CallToolResult::structured(v),
            Err(reason) => CallToolResult::structured_error(json!({"reason":reason})),
        })
    }
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct AddReceipt {
    receipt_id: Uuid,
    proposal_id: Uuid,
    portfolio_id: Uuid,
    plan_id: Uuid,
    target_session: NaiveDate,
    added: Vec<String>,
    already_waiting: Vec<String>,
    resulting_watchlist: Vec<String>,
    revision: i32,
}

pub(crate) async fn approve(api: &ApiClient, id: Uuid, tickers: &[String]) -> Result<Value, String> {
    let raw = api.approve_proposal(id,tickers).await.map_err(|e|match e {
        ApiError::Status(_,reqwest::StatusCode::CONFLICT) => "Approve-and-add conflict: the saved proposal is stale, blocked or exceeds current capacity. Check the current watchlist; nothing else was substituted.".to_owned(),
        ApiError::Status(_,reqwest::StatusCode::NOT_FOUND) => "Proposal is unavailable to this portfolio or planner.".to_owned(),
        ApiError::Status(_,reqwest::StatusCode::BAD_REQUEST) => "Approve-and-add rejected: select only distinct tickers in the saved proposal.".to_owned(),
        _ => format!("Addition not confirmed ({e}); no automatic retry."),
    })?;
    let invalid = "invalid approve-and-add receipt; no publication confirmed";
    let r: AddReceipt = serde_json::from_value(raw).map_err(|_| invalid.to_owned())?;
    let added = r.added.iter().collect::<BTreeSet<_>>();
    let retained = r.already_waiting.iter().collect::<BTreeSet<_>>();
    let final_set = r.resulting_watchlist.iter().collect::<BTreeSet<_>>();
    if r.proposal_id != id
        || r.portfolio_id != api.portfolio()
        || r.plan_id.is_nil()
        || r.receipt_id.is_nil()
        || r.revision < 1
        || added.len() != r.added.len()
        || retained.len() != r.already_waiting.len()
        || final_set.len() != r.resulting_watchlist.len()
        || !added.is_disjoint(&retained)
        || !added.iter().all(|t| tickers.contains(t))
        || !tickers.iter().all(|t| final_set.contains(t))
        || final_set.iter().any(|t| !valid_ticker(t))
        || added.union(&retained).copied().collect::<BTreeSet<_>>() != final_set
    {
        return Err(invalid.to_owned());
    }
    Ok(json!(r))
}
