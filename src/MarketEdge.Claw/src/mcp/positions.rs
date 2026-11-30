use std::{collections::BTreeSet, env, error::Error};

use chrono::DateTime;
use marketedge_swing_shadow::Market;
use rmcp::{
    ErrorData, RoleServer, ServerHandler, ServiceExt,
    model::{
        CallToolRequestParams, CallToolResponse, CallToolResult, ListToolsResult,
        PaginatedRequestParams, ServerCapabilities, ServerConfig, Tool, ToolAnnotations,
    },
    service::RequestContext,
    transport::stdio,
};
use rust_decimal::Decimal;
use serde::{Deserialize, Deserializer, Serialize};
use serde_json::{Number, Value, json};
use uuid::Uuid;

use crate::auth::{Access, ApiClient, ApiError, parse_uuid};

#[cfg(test)]
mod tests;

pub(super) const NAME: &str = "paper_position";
const ACTIONS: [&str; 4] = ["list", "entry", "update", "close"];
const ALLOWLIST: &str = "MARKETEDGE_PAPER_POSITION_ACTIONS";
const MARKET: &str = "MARKETEDGE_PAPER_MARKET";

fn allowlist(raw: &str) -> Result<BTreeSet<&'static str>, String> {
    let mut allowed = BTreeSet::new();
    for token in raw.split(',') {
        let action = ACTIONS
            .into_iter()
            .find(|&action| action == token.trim())
            .ok_or_else(|| {
                format!("{ALLOWLIST} requires comma-separated exact position actions")
            })?;
        if !allowed.insert(action) {
            return Err(format!("duplicate action in {ALLOWLIST}"));
        }
    }
    Ok(allowed)
}

pub(super) struct PositionTool {
    api: ApiClient,
    market: Market,
    allowed: BTreeSet<&'static str>,
}

pub(super) fn configured() -> Result<Option<PositionTool>, Box<dyn Error>> {
    let raw = match env::var(ALLOWLIST) {
        Err(env::VarError::NotPresent) => return Ok(None),
        value => value.map_err(|_| format!("invalid {ALLOWLIST}"))?,
    };
    let allowed = allowlist(&raw)?;
    let market = match env::var(MARKET).as_deref() {
        Ok("india") => Market::India,
        Ok("us") => Market::Us,
        _ => return Err(format!("{MARKET} must be india or us").into()),
    };
    Ok(Some(PositionTool {
        api: ApiClient::from_env(Access::Positions)?,
        market,
        allowed,
    }))
}

pub(crate) fn serve() -> Result<(), Box<dyn Error>> {
    let server = configured()?.ok_or_else(|| format!("missing {ALLOWLIST}"))?;
    crate::runtime()?.block_on(async {
        server.serve(stdio()).await?.waiting().await?;
        Ok(())
    })
}

fn id<'de, D: Deserializer<'de>>(de: D) -> Result<Uuid, D::Error> {
    parse_uuid(&String::deserialize(de)?)
        .ok_or_else(|| serde::de::Error::custom("expected a non-nil UUID"))
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
enum Instrument {
    Stock,
    Option,
    Future,
}
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
enum Direction {
    Long,
    Short,
}
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
enum Source {
    Simulated,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct List {}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Entry {
    #[serde(deserialize_with = "id")]
    request_id: Uuid,
    symbol: String,
    instrument_type: Instrument,
    direction: Direction,
    quantity: u32,
    contract_multiplier: u32,
    price: Number,
    observed_at: String,
    source: Source,
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Change {
    #[serde(deserialize_with = "id")]
    position_id: Uuid,
    #[serde(deserialize_with = "id")]
    request_id: Uuid,
    price: Number,
    observed_at: String,
    source: Source,
}

#[derive(Serialize, Deserialize)]
#[serde(tag = "action", rename_all = "lowercase")]
enum PositionAction {
    List(List),
    Entry(Entry),
    Update(Change),
    Close(Change),
}

fn validate_observation(
    price: &Number,
    observed_at: &str,
    allow_zero: bool,
) -> Result<(), ErrorData> {
    let text = price.to_string();
    let parsed = if text.contains(['e', 'E']) {
        Decimal::from_scientific(&text)
    } else {
        Decimal::from_str_exact(&text)
    };
    if !parsed.is_ok_and(|p| {
        (p > Decimal::ZERO || allow_zero && p.is_zero())
            && p <= Decimal::from(1_000_000_000)
            && p.normalize().scale() <= 6
    }) {
        return Err(ErrorData::invalid_params(
            "invalid paper price; at most 1 billion and six decimals, zero only for an option mark or close",
            None,
        ));
    }
    // The API checks freshness/monotonicity *after* replay lookup; preserve the original timestamp.
    if DateTime::parse_from_rfc3339(observed_at).is_err() {
        return Err(ErrorData::invalid_params(
            "observedAt requires a date, time and explicit UTC offset",
            None,
        ));
    }
    Ok(())
}

impl PositionAction {
    fn validate(&self) -> Result<(), ErrorData> {
        match self {
            Self::List(_) => Ok(()),
            Self::Entry(e) => {
                if e.symbol.trim().is_empty()
                    || e.symbol.encode_utf16().count() > 80
                    || e.symbol.chars().any(char::is_control)
                    || !(1..=1_000_000).contains(&e.quantity)
                    || !(1..=1_000_000).contains(&e.contract_multiplier)
                    || matches!(e.instrument_type, Instrument::Stock) && e.contract_multiplier != 1
                {
                    return Err(ErrorData::invalid_params(
                        "invalid paper symbol, quantity or contract multiplier",
                        None,
                    ));
                }
                validate_observation(&e.price, &e.observed_at, false)
            }
            Self::Update(c) | Self::Close(c) => {
                validate_observation(&c.price, &c.observed_at, true)
            }
        }
    }
}

fn response_id(value: &Value, field: &str) -> Option<Uuid> {
    value.get(field)?.as_str().and_then(parse_uuid)
}

impl PositionTool {
    pub(super) fn definition(&self) -> Tool {
        let id = json!({"type":"string","format":"uuid","description":"Hyphenated, non-nil UUID."});
        let count = json!({"type":"integer","minimum":1,"maximum":1_000_000});
        let mut properties = json!({"action":{"type":"string","enum":self.allowed}});
        let mut branches = Vec::new();
        for &action in &self.allowed {
            let mut fields = json!({"action":{"const":action}});
            if action != "list" {
                fields["requestId"] = id.clone();
                fields["source"] = json!({"type":"string","enum":["simulated"]});
                fields["observedAt"] = json!({"type":"string","format":"date-time","description":"Original observation with explicit UTC offset."});
                fields["price"] =
                    json!({"type":"number","maximum":1_000_000_000,"multipleOf":0.000001});
                fields["price"][if action != "entry" {
                    "minimum"
                } else {
                    "exclusiveMinimum"
                }] = json!(0);
                if action == "entry" {
                    fields["symbol"] = json!({"type":"string","minLength":1,"maxLength":80});
                    fields["instrumentType"] =
                        json!({"type":"string","enum":["stock","option","future"]});
                    fields["direction"] = json!({"type":"string","enum":["long","short"]});
                    fields["quantity"] = count.clone();
                    fields["contractMultiplier"] = count.clone();
                } else {
                    fields["positionId"] = id.clone();
                }
            }
            for (key, schema) in fields.as_object().unwrap() {
                if key != "action" {
                    properties[key] = schema.clone();
                }
            }
            branches.push(json!({"properties":fields,"required":fields.as_object().unwrap().keys().collect::<Vec<_>>(),
                "additionalProperties":false}));
        }
        // The shared field must accept the union; each action branch retains its own exact lower bound.
        if self.allowed.contains("close") || self.allowed.contains("update") {
            properties["price"]
                .as_object_mut()
                .unwrap()
                .remove("exclusiveMinimum");
            properties["price"]["minimum"] = json!(0);
        }
        super::tool(NAME, "Manage the bound PAPER portfolio: list open positions, record an entry, update only an existing mark, or close an agent-origin position. Never invent observations. Replay uncertain writes with the same requestId and payload.",
            json!({"type":"object","properties":properties,"required":["action"],"oneOf":branches,"additionalProperties":false}))
            .with_annotations(ToolAnnotations::new().read_only(self.allowed.len()==1 && self.allowed.contains("list")).open_world(true))
    }

    fn check(&self, req: &PositionAction, value: Value) -> Result<Value, ApiError> {
        let invalid = ApiError::Body("position-actions binding or receipt");
        let portfolio = Some(self.api.portfolio());
        if response_id(&value, "portfolioId") != portfolio {
            return Err(invalid);
        }
        let (request, target, status) = match req {
            PositionAction::List(_) => {
                let currency = match self.market {
                    Market::India => "INR",
                    Market::Us => "USD",
                };
                if value["currency"] != currency
                    || !value["positions"].as_array().is_some_and(|rows| {
                        rows.iter().all(|row| {
                            response_id(row, "portfolioId") == portfolio
                                && response_id(row, "id").is_some()
                        })
                    })
                {
                    return Err(invalid);
                }
                return Ok(value);
            }
            PositionAction::Entry(e) => (e.request_id, None, "open"),
            PositionAction::Close(c) => (c.request_id, Some(c.position_id), "closed"),
            PositionAction::Update(c) => {
                if !value["price"].is_number()
                    || !value["observedAt"]
                        .as_str()
                        .is_some_and(|s| DateTime::parse_from_rfc3339(s).is_ok())
                {
                    return Err(invalid);
                }
                (c.request_id, Some(c.position_id), "updated")
            }
        };
        let position = response_id(&value, "positionId");
        if response_id(&value, "requestId") != Some(request)
            || position.is_none()
            || (target.is_some() && position != target)
            || value["status"] != status
        {
            return Err(invalid);
        }
        Ok(value)
    }

    pub(super) async fn call(&self, args: Value) -> Result<CallToolResult, ErrorData> {
        if !args["action"]
            .as_str()
            .is_some_and(|action| self.allowed.contains(action))
        {
            return Err(ErrorData::invalid_params(
                "unknown, missing or disabled paper_position action",
                None,
            ));
        }
        let request: PositionAction = serde_json::from_value(args).map_err(|_| {
            ErrorData::invalid_params(
                "invalid or unknown fields for this paper_position action",
                None,
            )
        })?;
        request.validate()?;
        Ok(
            match self
                .api
                .position_action(&request)
                .await
                .and_then(|v| self.check(&request, v))
            {
                Ok(value) => CallToolResult::structured(value),
                Err(error) => CallToolResult::structured_error(json!({"reason":error.to_string()})),
            },
        )
    }
}

impl ServerHandler for PositionTool {
    fn get_info(&self) -> ServerConfig {
        ServerConfig::new(ServerCapabilities::builder().enable_tools().build()).with_instructions(
            "Use paper_position only for its configured actions in the bound PAPER portfolio.",
        )
    }
    async fn list_tools(
        &self,
        _: Option<PaginatedRequestParams>,
        _: RequestContext<RoleServer>,
    ) -> Result<ListToolsResult, ErrorData> {
        Ok(ListToolsResult {
            tools: vec![self.definition()],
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
        self.call(Value::Object(request.arguments.unwrap_or_default()))
            .await
            .map(Into::into)
    }
}
