use std::collections::BTreeSet;

use chrono::{NaiveDate, Utc};
use marketedge_swing_shadow::{Market, Session, valid_ticker};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use uuid::Uuid;

const INVALID_SCREEN: &str = "not a ready current or upcoming screen for the bound PAPER portfolio";
const INVALID_RECEIPT: &str = "invalid active plan receipt from the PAPER API";

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Header<'a> {
    schema_version: &'a str,
    snapshot_id: &'a str,
    portfolio_id: Uuid,
    market: Market,
    target_session: NaiveDate,
    session: Session,
    prerequisites_ready: bool,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct ActiveReceipt {
    plan_id: Uuid,
    target_session: NaiveDate,
    tickers: Vec<String>,
    count: usize,
    created: bool,
    revision: i32,
}

/// Project the screen into chat-safe fields. Never return the raw screen, a model prompt,
/// a roster of pending setups, or an upstream deserialization error (which can quote inputs).
pub(crate) fn status(
    screen: &Value,
    portfolio: Uuid,
    market: Option<Market>,
    scheduled: Option<NaiveDate>,
) -> Result<Value, &'static str> {
    let h = Header::deserialize(screen).map_err(|_| INVALID_SCREEN)?;
    let tz = match h.market {
        Market::India => chrono_tz::Asia::Kolkata,
        Market::Us => chrono_tz::America::New_York,
    };
    let now = Utc::now();
    if h.schema_version != "marketedge.swing-shadow.v1"
        || h.portfolio_id != portfolio
        || market.is_some_and(|m| m != h.market)
        || !h.prerequisites_ready
        || h.snapshot_id.len() != 64
        || !h.snapshot_id.bytes().all(|b| b.is_ascii_hexdigit())
        || h.target_session != h.session.date
        || h.session.close <= now
        || scheduled.is_some() && h.session.open <= now
        || h.session.open >= h.session.close
        || h.session.open.with_timezone(&tz).date_naive() != h.target_session
        || h.session.close.with_timezone(&tz).date_naive() != h.target_session
        || scheduled
            .is_some_and(|d| d != now.with_timezone(&tz).date_naive() || d >= h.target_session)
    {
        return Err(INVALID_SCREEN);
    }

    let mut result = json!({
        "market": h.market, "portfolioId": portfolio, "targetSession": h.target_session
    });
    match (
        screen.get("acceptedPlan"),
        screen.get("candidates"),
        screen.get("eligibleCount"),
    ) {
        (Some(plan), None, None) => {
            let r = ActiveReceipt::deserialize(plan).map_err(|_| INVALID_RECEIPT)?;
            if r.plan_id.is_nil()
                || r.target_session != h.target_session
                || r.created
                || r.revision < 1
                || r.count > 30
                || r.count != r.tickers.len()
                || r.tickers.iter().any(|t| !valid_ticker(t))
                || r.tickers.iter().collect::<BTreeSet<_>>().len() != r.count
            {
                return Err(INVALID_RECEIPT);
            }
            result["status"] = json!("prepared");
            result["acceptedPlan"] = json!(r);
        }
        (None, Some(Value::Array(rows)), Some(count))
            if count.as_u64() == Some(rows.len() as u64) =>
        {
            result["status"] = json!("notPrepared");
            result["nextStep"] = json!(
                "Use the direct paper-plan-budgeted runner to prepare the watchlist outside chat."
            );
        }
        _ => return Err(INVALID_SCREEN),
    }
    Ok(result)
}
