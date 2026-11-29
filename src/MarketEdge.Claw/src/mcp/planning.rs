use chrono::{NaiveDate, Utc};
use marketedge_swing_shadow::{Context, Market, Session, valid_ticker};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use uuid::Uuid;

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct PlanReceipt {
    pub plan_id: Uuid,
    pub target_session: NaiveDate,
    pub tickers: Vec<String>,
    pub count: usize,
    pub created: bool,
    pub revision: i32,
}

impl PlanReceipt {
    pub(super) fn check(&self, target: NaiveDate) -> Result<(), String> {
        if self.plan_id.is_nil()
            || self.target_session != target
            || self.count != self.tickers.len()
            || self.count > 30
            || self.revision < 1
            || self.tickers.iter().any(|t| !valid_ticker(t))
            || self
                .tickers
                .iter()
                .collect::<std::collections::BTreeSet<_>>()
                .len()
                != self.count
        {
            return Err("invalid plan receipt from the PAPER API".into());
        }
        Ok(())
    }

    pub(super) fn result(&self, portfolio: Uuid, snapshot: &str) -> Value {
        let mut result = json!(self);
        result["accepted"] = json!(true);
        result["portfolioId"] = json!(portfolio);
        result["snapshotId"] = json!(snapshot);
        result
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct Prepared {
    schema_version: String,
    pub snapshot_id: String,
    portfolio_id: Uuid,
    pub market: Market,
    session: Session,
    prerequisites_ready: bool,
    pub accepted_plan: PlanReceipt,
}

impl Prepared {
    pub(super) fn check(&self, portfolio: Uuid) -> Result<(), String> {
        let tz = match self.market {
            Market::India => chrono_tz::Asia::Kolkata,
            Market::Us => chrono_tz::America::New_York,
        };
        if self.schema_version != "marketedge.swing-shadow.v1"
            || self.portfolio_id != portfolio
            || self.snapshot_id.is_empty()
            || !self.prerequisites_ready
            || self.session.open <= Utc::now()
            || self.session.close <= self.session.open
            || self.accepted_plan.created
            || self.session.open.with_timezone(&tz).date_naive() != self.session.date
            || self.session.close.with_timezone(&tz).date_naive() != self.session.date
        {
            return Err(
                "accepted plan is not a ready next-session receipt for the bound portfolio".into(),
            );
        }
        self.accepted_plan.check(self.session.date)
    }
}

#[derive(Deserialize)]
#[serde(untagged)]
pub(crate) enum PlanningContext {
    Prepared(Prepared),
    Select(Box<Context>),
}
