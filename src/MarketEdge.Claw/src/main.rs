use std::{env, error::Error, fs::File, io::Read, process::ExitCode};

use serde::de::DeserializeOwned;

use marketedge_swing_shadow::{Context, Selection, SlotInput, evaluate, prompt};

mod auth;
mod mcp;
mod planner;
mod runner;
mod swing_mcp;

const MAX_FILE_BYTES: u64 = 8 * 1024 * 1024;
const USAGE: &str = "Usage: marketedge-swing-shadow prompt <context.json>\n\
                    Or:    marketedge-swing-shadow check <context.json> <selection.json|-> <slot.json>\n\
                    Or:    marketedge-swing-shadow mcp <context.json>\n\
                    Or:    marketedge-swing-shadow paper-mcp\n\
                    Or:    marketedge-swing-shadow paper-entry-mcp\n\
                    Or:    marketedge-swing-shadow paper-positions-mcp\n\
                    Or:    marketedge-swing-shadow paper-swing-mcp\n\
                    Or:    marketedge-swing-shadow paper-monitor\n\
                    Or:    marketedge-swing-shadow paper-plan-budgeted [YYYY-MM-DD | --force]\n\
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
    match args.as_slice() {
        [command, context] if command == "prompt" => print!("{}", prompt(&read(context)?)?),
        [command, context] if command == "mcp" => mcp::serve(read(context)?)?,
        [command] if command == "paper-mcp" => mcp::serve_paper()?,
        [command, rest @ ..] if command == "paper-plan-budgeted" => {
            planner::run(rest)?;
        }
        [command] if command == "paper-entry-mcp" => mcp::serve_paper_entries()?,
        [command] if command == "paper-positions-mcp" => mcp::positions::serve()?,
        [command] if command == "paper-swing-mcp" => swing_mcp::serve()?,
        [command] if command == "paper-monitor" => runner::run(runner::Mode::Execute)?,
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
