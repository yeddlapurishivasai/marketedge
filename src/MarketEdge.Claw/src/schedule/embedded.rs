use super::*;
use serde_json::Value;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Calendar {
    portfolio_id: Uuid,
    market: Market,
    enabled: bool,
    watchlist_clock_ist: String,
    next: Vec<Window>,
}

fn calendar(value: Value, market: Market, id: Uuid) -> Result<Calendar, Box<dyn Error>> {
    let c: Calendar = serde_json::from_value(value)?;
    let mut slots = std::collections::BTreeSet::new();
    if c.market != market || c.portfolio_id != id || c.watchlist_clock_ist != if market == Market::India {"22:00"} else {"05:00"}
        || !c.enabled && !c.next.is_empty() || c.next.len() > 3 || c.next.iter().any(|w|
            !matches!(w.slot.as_str(),"watchlist"|"morning"|"afternoon") || !slots.insert(&w.slot)
            || w.expires_at-w.due_at != TimeDelta::minutes(5)) {
        return Err("unverified embedded schedule binding".into());
    }
    Ok(c)
}

pub(crate) async fn preview(api: &ApiClient, market: Market) -> Result<Value, Box<dyn Error>> {
    let status = api.embedded_status().await?;
    calendar(status.clone(), market, api.portfolio())?;
    Ok(status)
}

pub(crate) async fn native_tick(market: Market, lane: &str) -> Result<(), Box<dyn Error>> {
    let mut api = ApiClient::embedded_market(market)?;
    let c = calendar(api.embedded_status().await?, market, api.portfolio())?;
    let now = Utc::now();
    let Some(w) = c.next.iter().find(|w| w.expires_at > now && w.due_at <= now &&
        ((lane == "watchlist" && w.slot == "watchlist") || (lane == "paper" && w.slot != "watchlist")))
        else { return Ok(()); };
    let plan = w.slot == "watchlist";
    let Response { job } = api.embedded_claim(plan, market).await?;
    let Some(job) = job else { return Ok(()); };
    if job.job_id.is_nil() || job.market != market || job.portfolio_id != api.portfolio()
        || job.window.session != w.session || job.window.slot != w.slot || job.window.due_at != w.due_at
        || job.window.expires_at != w.expires_at {
        return Err("embedded claim does not match verified opportunity".into());
    }
    let remaining = (w.expires_at - Utc::now()).to_std().unwrap_or_default();
    api.guard_job(Some(job.job_id));
    let mut published = None;
    let result = tokio::time::timeout(remaining, async {
        if plan {
            planner::publish_scheduled(&api, market, w.session).await.map(|r| published = Some(r)).map_err(|why|
                if why.contains("budget") || why.contains("reservation") {"budget_blocked"}
                else if why.contains("inference") {"provider_unavailable"} else {"planner_blocked"})
        } else {
            let r = api.manual_paper_run().await.map_err(|_| "swing_blocked")?;
            if matches!(r["status"].as_str(),Some("processed"|"already_processed"))
                && r["windowStart"].as_str().and_then(|v| v.parse::<DateTime<Utc>>().ok()) == Some(w.due_at)
                && r["session"] == serde_json::json!(w.session) {
                if r["actions"].as_array().is_some_and(|a| a.iter().any(|x| matches!(x["reason"].as_str(),
                    Some("missing_holding_marks"|"no_fresh_holding_mark"|"no_fresh_entry_mark"|"risk_off_no_fresh_mark")))) {
                    Err("market_data_unavailable")
                } else { Ok(()) }
            } else { Err("invalid_receipt") }
        }
    }).await;
    api.guard_job(None);
    let error = result.unwrap_or(Err("window_elapsed")).err();
    api.embedded_finish(plan,job.job_id,error).await?;
    if let Some(r) = published {
        if api.notify_watchlist_run(r.plan_id,if r.created {"published"} else {"already_published"}).await.is_err() {
            return Err("Watchlist saved; Telegram delivery unconfirmed. Do not replay.".into());
        }
    }
    eprintln!("claw schedule: {market:?} {} {}",w.slot,error.unwrap_or("succeeded"));
    match error { None => Ok(()), Some(e) => Err(e.into()) }
}
