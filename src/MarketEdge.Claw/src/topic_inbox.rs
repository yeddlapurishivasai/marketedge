use crate::{auth::ApiClient, mcp::planning, planner, schedule};
use marketedge_swing_shadow::Market;
use serde::Deserialize;
use serde_json::{json,Value};
use std::{error::Error,time::Duration};
use uuid::Uuid;

#[derive(Deserialize)]
#[serde(rename_all="camelCase")]
struct Command {
    receipt: Uuid,
    portfolio_id: Uuid,
    market: Market,
    action: String,
    question: String,
}

async fn handle(cmd: Command) -> Result<(),Box<dyn Error>> {
    let mut api=ApiClient::embedded_market(cmd.market)?;
    if cmd.receipt.is_nil() || cmd.portfolio_id!=api.portfolio() || cmd.question.len()>8000 {
        return Err("unbound Telegram command".into());
    }
    let reply: Result<Option<String>,Box<dyn Error>> = async {
        Ok(match cmd.action.as_str() {
            "watchlist" if cmd.question.is_empty() => {
                api.watchlist_run=Some(cmd.receipt);
                let result=planner::update_from_owner(&api,cmd.market).await?;
                if result.pointer("/telegram/sent").and_then(Value::as_bool)==Some(true) {None}
                else {Some("Watchlist run completed; Telegram delivery of the resulting list was not confirmed. Check MarketEdge Activity.".into())}
            }
            "paper" if cmd.question.is_empty() => {
                let r=api.manual_paper_run().await?;
                Some(format!("Paper evaluation: {}. Actions: {}.",r["status"].as_str().unwrap_or("unknown"),
                    r["actions"].as_array().into_iter().flatten().map(|a|
                        format!("{} {}",a["kind"].as_str().unwrap_or(""),a["reason"].as_str().unwrap_or("")))
                        .collect::<Vec<_>>().join("; ")))
            }
            "schedule" if cmd.question.is_empty() => {
                let calendar=schedule::embedded::preview(&api,cmd.market).await?;
                Some(format!("Schedule {}. Next verified windows (UTC): {}",if calendar["enabled"]==true {"enabled"} else {"disabled"},
                    calendar["next"].as_array().into_iter().flatten().map(|w|
                        format!("{}: {}",w["slot"].as_str().unwrap_or(""),w["dueAt"].as_str().unwrap_or("")))
                        .collect::<Vec<_>>().join("; ")))
            }
            "ask" if !cmd.question.trim().is_empty() => {
                let context=planning::status(&api.screen(None).await?,api.portfolio(),Some(cmd.market),None)?;
                Some(planner::answer_topic(&cmd.question,context).await?)
            }
            // A direct message to the bot has no topic, so answer from both bound portfolios.
            "ask_private" if !cmd.question.trim().is_empty() && cmd.market==Market::India => {
                let mut markets=serde_json::Map::new();
                for (name,market) in [("india",Market::India),("us",Market::Us)] {
                    let bound=ApiClient::embedded_market(market)?;
                    let status=match bound.screen(None).await {
                        Ok(screen)=>planning::status(&screen,bound.portfolio(),Some(market),None).ok(),
                        Err(_)=>None,
                    };
                    markets.insert(name.into(),status.unwrap_or_else(||json!({"unavailable":true})));
                }
                Some(planner::answer_topic(&cmd.question,Value::Object(markets)).await?)
            }
            _=>return Err("unsupported Telegram action".into())
        })
    }.await;
    if let Some(text)=reply.unwrap_or_else(|_|Some("Run not confirmed. Check MarketEdge Activity before trying again; no automatic retry.".into())) {
        api.reply_telegram(cmd.receipt,&text.chars().take(1450).collect::<String>()).await?;
    }
    Ok(())
}

pub(crate) async fn listen() -> Result<(),Box<dyn Error>> {
    let api=ApiClient::embedded_market(Market::India)?;
    let listener=Uuid::new_v4();
    loop {
        let wait=match api.next_telegram(listener).await {
            Ok(r) if r["status"]=="awaiting_owner_link"=>15,
            Ok(r) if r["status"]=="listening"=>1,
            Ok(r) if r["status"]=="command"=> {
                let cmd: Command=serde_json::from_value(r["command"].clone())?;
                if handle(cmd).await.is_err() {eprintln!("Telegram command delivery unconfirmed; not retried");}
                1
            }
            _=>{eprintln!("Telegram inbox unavailable; no action dispatched");20}
        };
        tokio::time::sleep(Duration::from_secs(wait)).await;
    }
}
