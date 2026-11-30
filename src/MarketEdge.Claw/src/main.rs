use std::{env, error::Error, fs::File, io::Read, process::ExitCode};

use serde::de::DeserializeOwned;

use marketedge_swing_shadow::{Context, Selection, SlotInput, evaluate, prompt};

mod auth;
mod mcp;
mod planner;
mod runner;
mod schedule;
mod swing_mcp;
mod topic_inbox;

const MAX_FILE_BYTES: u64 = 8 * 1024 * 1024;
const USAGE: &str = "Usage: marketedge-swing-shadow prompt <context.json>\n\
                    Or:    marketedge-swing-shadow check <context.json> <selection.json|-> <slot.json>\n\
                    Or:    marketedge-swing-shadow mcp <context.json>\n\
                    Or:    marketedge-swing-shadow paper-mcp\n\
                    Or:    marketedge-swing-shadow paper-paired-mcp\n\
                    Or:    marketedge-swing-shadow paper-telegram-settings-mcp\n\
                    Or:    marketedge-swing-shadow paper-entry-mcp\n\
                    Or:    marketedge-swing-shadow paper-positions-mcp\n\
                    Or:    marketedge-swing-shadow paper-swing-mcp\n\
                    Or:    marketedge-swing-shadow paper-monitor\n\
                    Or:    marketedge-swing-shadow paper-schedule-worker planner|executor [--status|--once]\n\
                    Or:    marketedge-swing-shadow paper-plan-budgeted [YYYY-MM-DD | --force]\n\
                    Or:    marketedge-swing-shadow paper-watchlist-readiness\n\
                    Or:    marketedge-swing-shadow paper-shadow-monitor";

fn runtime() -> std::io::Result<tokio::runtime::Runtime> {
    tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
}

fn read<T: DeserializeOwned>(path: &str) -> Result<T, Box<dyn Error>> {
    let mut bytes = Vec::new();
    File::open(path)?
        .take(MAX_FILE_BYTES + 1)
        .read_to_end(&mut bytes)?;
    if bytes.len() as u64 > MAX_FILE_BYTES {
        return Err(format!("{path}: input exceeds {MAX_FILE_BYTES} bytes").into());
    }
    serde_json::from_slice(&bytes).map_err(|error| format!("{path}: {error}").into())
}

fn run() -> Result<(), Box<dyn Error>> {
    let args: Vec<_> = env::args().skip(1).collect();
    auth::guard_federated_command(&args)?;
    match args.as_slice() {
        [command, context] if command == "prompt" => print!("{}", prompt(&read(context)?)?),
        [command, context] if command == "mcp" => mcp::serve(read(context)?)?,
        [command] if command == "paper-mcp" => mcp::serve_paper(false)?,
        [command] if command == "paper-paired-mcp" => mcp::serve_paper(true)?,
        [command] if command == "paper-owner-update-once" => {
            let mut api = auth::ApiClient::from_env(auth::Access::Plan)?;
            api.watchlist_run = Some(uuid::Uuid::new_v4());
            if !api.is_chat_identity() { return Err("owner chat planning identity required".into()); }
            let market = match env::var("MARKETEDGE_PAPER_MARKET").as_deref() {
                Ok("india") => marketedge_swing_shadow::Market::India,
                Ok("us") => marketedge_swing_shadow::Market::Us,
                _ => return Err("fixed paper market required".into()),
            };
            println!("{}", serde_json::to_string(&runtime()?.block_on(planner::update_from_owner(&api, market))?)?);
        }
        [command] if command == "paper-owner-evaluate-once" => {
            let api = auth::ApiClient::from_env(auth::Access::Plan)?;
            println!("{}", serde_json::to_string(&runtime()?.block_on(api.manual_paper_run())?)?);
        }
        [command] if command == "paper-owner-telegram-inbox" => runtime()?.block_on(topic_inbox::listen())?,
        [command, market, lane] if command == "paper-native-cron" && matches!(lane.as_str(),"paper"|"watchlist") => {
            let market = match market.as_str() {
                "india"=> marketedge_swing_shadow::Market::India, "us"=>marketedge_swing_shadow::Market::Us,
                _=>return Err("unknown cron market".into()),
            };
            runtime()?.block_on(schedule::embedded::native_tick(market,lane))?;
        }
        [command] if command == "paper-claw-schedule-status" => {
            let market = match env::var("MARKETEDGE_PAPER_MARKET").as_deref() {
                Ok("india") => marketedge_swing_shadow::Market::India, Ok("us") => marketedge_swing_shadow::Market::Us,
                _ => return Err("fixed paper market required".into()),
            };
            let api = auth::ApiClient::embedded_market(market)?;
            println!("{}",runtime()?.block_on(schedule::embedded::preview(&api,market))?);
        }
        [command] if command == "paper-watchlist-readiness" => {
            let market = match env::var("MARKETEDGE_PAPER_MARKET").as_deref() {
                Ok("india") => marketedge_swing_shadow::Market::India, Ok("us") => marketedge_swing_shadow::Market::Us,
                _ => return Err("fixed paper market required".into()),
            };
            let mut api = auth::ApiClient::embedded_market(market)?;
            api.watchlist_run = Some(uuid::Uuid::new_v4());
            println!("{}", runtime()?.block_on(planner::watchlist_readiness(&api, market))?);
        }
        [command, id, symbols @ ..] if command == "paper-owner-apply-saved" => {
            let api = auth::ApiClient::from_env(auth::Access::Plan)?;
            let id = auth::parse_uuid(id).ok_or("invalid proposal id")?;
            if !api.is_chat_identity() || !(1..=10).contains(&symbols.len()) ||
                symbols.iter().any(|v| !marketedge_swing_shadow::valid_ticker(v)) ||
                symbols.iter().collect::<std::collections::BTreeSet<_>>().len() != symbols.len() {
                return Err("expected explicit distinct saved tickers".into());
            }
            let result = runtime()?.block_on(async {
                let receipt = mcp::paired::approve(&api,id,symbols).await?;
                let status = if receipt["added"].as_array().is_some_and(|v| v.is_empty()) {"no_new_picks"} else {"updated"};
                Ok::<_, String>(planner::notify_owner_result(&api, serde_json::json!({"status":status,"receipt":receipt})).await)
            })?;
            println!("{result}");
        }
        [command] if command == "paper-telegram-settings-mcp" => mcp::telegram_settings::serve()?,
        [command, rest @ ..] if command == "paper-plan-budgeted" => {
            planner::run(rest)?;
        }
        [command] if command == "paper-entry-mcp" => mcp::serve_paper_entries()?,
        [command] if command == "paper-positions-mcp" => mcp::positions::serve()?,
        [command] if command == "paper-swing-mcp" => swing_mcp::serve()?,
        [command] if command == "paper-monitor" => runner::run(runner::Mode::Execute)?,
        [command, rest @ ..] if command == "paper-schedule-worker" => schedule::run(rest)?,
        [command] if command == "paper-shadow-monitor" => runner::run(runner::Mode::Observe)?,
        [command, context, selection, slot] if command == "check" => {
            let context: Context = read(context)?;
            let selection: Result<Option<Selection>, _> = if selection == "-" {
                Ok(None)
            } else {
                read(selection).map(Some)
            };
            let slot: SlotInput = read(slot)?;
            let mut report = evaluate(
                &context,
                selection.as_ref().ok().and_then(Option::as_ref),
                &slot,
            )?;
            if let Err(error) = selection {
                report.plan_error = Some(format!("unreadable next-session plan: {error}"));
            }
            println!("{}", serde_json::to_string_pretty(&report)?);
        }
        _ => return Err(USAGE.into()),
    }
    Ok(())
}

fn main() -> ExitCode {
    match run() {
        Ok(()) => ExitCode::SUCCESS,
        Err(error) => {
            eprintln!("{error}");
            ExitCode::FAILURE
        }
    }
}
