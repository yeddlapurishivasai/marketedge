use std::{
    fs,
    io::{BufRead, BufReader, Write},
    path::{Path, PathBuf},
    process::{Child, ChildStdin, Command, Stdio},
    sync::mpsc::{self, Receiver},
    thread,
    time::Duration,
};

use serde_json::{Value, json};

const BIN: &str = env!("CARGO_BIN_EXE_marketedge-swing-shadow");
const TIMEOUT: Duration = Duration::from_secs(10);

fn example(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("examples")
        .join(name)
}

struct TestSnapshot(PathBuf);

impl TestSnapshot {
    fn new(label: &str) -> Self {
        let parent = Path::new(BIN).parent().unwrap();
        let dir = parent.join(format!("mcp-{}-{label}", std::process::id()));
        fs::create_dir(&dir).unwrap();
        Self(dir)
    }

    fn path(&self) -> PathBuf {
        self.0.join("context.json")
    }
}

impl Drop for TestSnapshot {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

struct Client {
    child: Child,
    stdin: Option<ChildStdin>,
    lines: Receiver<String>,
}

impl Client {
    fn start(path: &Path) -> Self {
        Self::spawn(Command::new(BIN).arg("mcp").arg(path))
    }

    fn spawn(command: &mut Command) -> Self {
        let mut child = command
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()
            .unwrap();
        let stdin = child.stdin.take();
        let stdout = child.stdout.take().unwrap();
        let (sender, lines) = mpsc::channel();
        thread::spawn(move || {
            for line in BufReader::new(stdout).lines() {
                if sender.send(line.unwrap()).is_err() {
                    break;
                }
            }
        });
        Self {
            child,
            stdin,
            lines,
        }
    }

    fn send(&mut self, message: Value) {
        let stdin = self.stdin.as_mut().unwrap();
        writeln!(stdin, "{message}").unwrap();
        stdin.flush().unwrap();
    }

    fn request(&mut self, id: u32, method: &str, params: Value) -> Value {
        self.send(json!({"jsonrpc": "2.0", "id": id, "method": method, "params": params}));
        let line = self.lines.recv_timeout(TIMEOUT).expect("MCP response");
        let response: Value = serde_json::from_str(&line).expect("stdout must be MCP JSON");
        assert_eq!(response["jsonrpc"], "2.0");
        assert_eq!(response["id"], id);
        response
    }

    fn call(&mut self, id: u32, name: &str, arguments: Value) -> Value {
        self.request(
            id,
            "tools/call",
            json!({"name": name, "arguments": arguments}),
        )
    }

    fn close(mut self) {
        self.stdin.take();
        assert_eq!(
            self.lines.recv_timeout(TIMEOUT),
            Err(mpsc::RecvTimeoutError::Disconnected)
        );
        assert!(self.child.wait().unwrap().success());
    }
}

impl Drop for Client {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

fn positions_command(mode: &str) -> Command {
    let mut command = Command::new(BIN);
    command
        .arg(mode)
        .env("MARKETEDGE_PAPER_API_BASE", "http://127.0.0.1:1")
        .env(
            "MARKETEDGE_PAPER_PORTFOLIO_ID",
            "00000000-0000-0000-0000-000000000001",
        )
        .env(
            "MARKETEDGE_PAPER_API_APP_ID",
            "00000000-0000-0000-0000-000000000002",
        )
        .env("MARKETEDGE_PAPER_POSITIONS_AUTH", "managed-identity")
        .env(
            "MARKETEDGE_PAPER_POSITIONS_CLIENT_ID",
            "00000000-0000-0000-0000-000000000003",
        )
        .env("MARKETEDGE_PAPER_MARKET", "india")
        .env("MARKETEDGE_PAPER_PLAN_AUTH", "managed-identity")
        .env_remove("MARKETEDGE_PAPER_PLAN_CLIENT_ID")
        .env_remove("MARKETEDGE_PAPER_CHAT_PREVIEW")
        .env_remove("MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST")
        .env_remove("MARKETEDGE_FOUNDRY_MODEL")
        .env_remove("MARKETEDGE_FOUNDRY_ENDPOINT")
        .env_remove("MARKETEDGE_FOUNDRY_API_KEY")
        .env_remove("MARKETEDGE_PAPER_POSITION_ACTIONS");
    command
}

#[test]
fn telegram_settings_stdio_is_read_only_even_when_other_features_are_enabled() {
    let mut mcp = Client::spawn(
        positions_command("paper-telegram-settings-mcp")
            .env("MARKETEDGE_PAPER_CHAT_PREVIEW", "1")
            .env("MARKETEDGE_PAPER_POSITION_ACTIONS", "list,close"),
    );
    let init = mcp.request(1, "initialize", json!({
        "protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"settings-fixture","version":"1"}
    }));
    assert!(init["result"]["capabilities"]["tools"].is_object());
    mcp.send(json!({"jsonrpc":"2.0","method":"notifications/initialized"}));
    let listing = mcp.request(2, "tools/list", json!({}));
    let tools = listing["result"]["tools"].as_array().unwrap();
    assert_eq!(tools.len(), 1);
    assert_eq!(tools[0]["name"], "telegram_get_settings");
    assert_eq!(tools[0]["annotations"]["readOnlyHint"], true);
    assert_eq!(tools[0]["inputSchema"]["additionalProperties"], false);
    assert_eq!(
        mcp.call(3, "telegram_get_settings", json!({"portfolioId":"foreign"}))["error"]["code"],
        -32602
    );
    for (index, name) in [
        "telegram_send",
        "paper_run_swing",
        "paper_force_watchlist_preview",
        "paper_prepare_watchlist",
        "paper_approve_and_add",
        "paper_position",
    ]
    .iter()
    .enumerate()
    {
        assert_eq!(
            mcp.call(4 + index as u32, name, json!({}))["error"]["code"],
            -32602
        );
    }
    mcp.close();
}

#[test]
fn position_permissions_filter_action_schema_and_dispatch_independently() {
    let actions = ["list", "entry", "update", "close"];
    for (i, allowed) in actions.iter().enumerate() {
        let mut mcp = Client::spawn(
            positions_command("paper-positions-mcp")
                .env("MARKETEDGE_PAPER_POSITION_ACTIONS", allowed),
        );
        let initialized = mcp.request(
            1,
            "initialize",
            json!({
                "protocolVersion": "2025-11-25", "capabilities": {},
                "clientInfo": {"name": "synthetic-positions-stdio-test", "version": "1"}
            }),
        );
        assert!(initialized["result"]["capabilities"]["tools"].is_object());
        mcp.send(json!({"jsonrpc": "2.0", "method": "notifications/initialized"}));
        let listed = mcp.request(2, "tools/list", json!({}));
        let exposed = listed["result"]["tools"].as_array().unwrap();
        assert_eq!(exposed.len(), 1);
        assert_eq!(exposed[0]["name"], "paper_position");
        assert_eq!(exposed[0]["annotations"]["readOnlyHint"], i == 0);
        let schema = &exposed[0]["inputSchema"];
        assert_eq!(schema["additionalProperties"], false);
        assert_eq!(schema["properties"]["action"]["enum"], json!([allowed]));
        assert_eq!(schema["oneOf"].as_array().unwrap().len(), 1);
        let branch = &schema["oneOf"][0];
        let mut required: Vec<_> = branch["required"]
            .as_array()
            .unwrap()
            .iter()
            .map(|v| v.as_str().unwrap())
            .collect();
        required.sort_unstable();
        assert_eq!(
            required,
            match *allowed {
                "list" => vec!["action"],
                "entry" => vec![
                    "action",
                    "contractMultiplier",
                    "direction",
                    "instrumentType",
                    "observedAt",
                    "price",
                    "quantity",
                    "requestId",
                    "source",
                    "symbol"
                ],
                _ => vec![
                    "action",
                    "observedAt",
                    "positionId",
                    "price",
                    "requestId",
                    "source"
                ],
            }
        );
        for field in [
            "url",
            "portfolioId",
            "market",
            "revision",
            "expectedRevision",
        ] {
            assert!(schema["properties"].get(field).is_none());
            assert_eq!(
                mcp.call(3, "paper_position", json!({"action":allowed, (field): 42}))["error"]["code"],
                -32602
            );
        }
        for disabled in actions.iter().filter(|name| name != &allowed) {
            let rejected = mcp.call(4, "paper_position", json!({"action":disabled}));
            assert_eq!(rejected["error"]["code"], -32602);
            assert!(
                rejected["error"]["message"]
                    .as_str()
                    .unwrap()
                    .contains("disabled")
            );
        }
        mcp.close();
    }
}

#[test]
fn positions_fail_closed_on_invalid_binding_policy_or_shared_identity() {
    for (name, value) in [
        ("MARKETEDGE_PAPER_POSITION_ACTIONS", Some("*")),
        ("MARKETEDGE_PAPER_POSITION_ACTIONS", Some("")),
        ("MARKETEDGE_PAPER_POSITION_ACTIONS", Some("list,list")),
        ("MARKETEDGE_PAPER_POSITION_ACTIONS", None),
        ("MARKETEDGE_PAPER_MARKET", Some("global")),
        ("MARKETEDGE_PAPER_POSITIONS_AUTH", None),
        ("MARKETEDGE_PAPER_POSITIONS_CLIENT_ID", None),
        (
            "MARKETEDGE_PAPER_PORTFOLIO_ID",
            Some("00000000-0000-0000-0000-000000000000"),
        ),
    ] {
        let mut command = positions_command("paper-positions-mcp");
        command
            .env("MARKETEDGE_PAPER_POSITION_ACTIONS", "list")
            .env("MARKETEDGE_PAPER_EXEC_AUTH", "managed-identity")
            .env(
                "MARKETEDGE_PAPER_EXEC_CLIENT_ID",
                "00000000-0000-0000-0000-000000000004",
            );
        if let Some(value) = value {
            command.env(name, value);
        } else {
            command.env_remove(name);
        }
        let output = command.output().unwrap();
        assert!(!output.status.success());
        assert!(String::from_utf8_lossy(&output.stderr).contains(name));
    }
}

#[test]
fn paper_planner_exposes_positions_only_on_explicit_per_portfolio_opt_in() {
    for opted_in in [false, true] {
        let mut command = positions_command("paper-mcp");
        if opted_in {
            command.env("MARKETEDGE_PAPER_POSITION_ACTIONS", "list,update");
        }
        let mut mcp = Client::spawn(&mut command);
        let initialized = mcp.request(
            1,
            "initialize",
            json!({
                "protocolVersion":"2025-11-25","capabilities":{},
                "clientInfo":{"name":"planner-isolation-test","version":"1"}
            }),
        );
        assert!(initialized["result"]["capabilities"]["tools"].is_object());
        mcp.send(json!({"jsonrpc":"2.0","method":"notifications/initialized"}));
        let listed = mcp.request(2, "tools/list", json!({}));
        let names: Vec<_> = listed["result"]["tools"]
            .as_array()
            .unwrap()
            .iter()
            .map(|t| t["name"].as_str().unwrap())
            .collect();
        assert_eq!(
            listed["result"]["tools"][0]["annotations"]["readOnlyHint"],
            true
        );
        for unavailable in [
            "paper_submit_plan",
            "paper_run_watchlist",
            "swing_get_prompt",
            "paper_force_watchlist_preview",
        ] {
            let denied = mcp.call(3, unavailable, json!({"reply":"{}"}));
            assert_eq!(denied["error"]["message"], "unknown tool");
        }
        if opted_in {
            assert_eq!(names, ["paper_get_context", "paper_position"]);
            assert_eq!(
                listed["result"]["tools"][1]["inputSchema"]["properties"]["action"]["enum"],
                json!(["list", "update"])
            );
            let denied = mcp.call(3, "paper_position", json!({"action":"entry"}));
            assert!(
                denied["error"]["message"]
                    .as_str()
                    .unwrap()
                    .contains("disabled")
            );
        } else {
            assert_eq!(names, ["paper_get_context"]);
            assert_eq!(
                mcp.call(3, "paper_position", json!({"action":"list"}))["error"]["message"],
                "unknown tool"
            );
        }
        mcp.close();
    }
}

fn preview_command() -> Command {
    planner_chat_command("paper-mcp")
}

fn planner_chat_command(mode: &str) -> Command {
    let mut cmd = positions_command(mode);
    cmd.env("MARKETEDGE_PAPER_CHAT_PREVIEW", "1")
        .env("MARKETEDGE_FOUNDRY_MODEL", "gpt-6-sol")
        .env(
            "MARKETEDGE_FOUNDRY_ENDPOINT",
            "https://fixture.openai.azure.com/openai/v1/responses",
        )
        .env("MARKETEDGE_FOUNDRY_API_KEY", "not-a-live-key");
    cmd
}

#[test]
fn interactive_writes_require_a_separate_paired_child_and_explicit_scope() {
    let make = || {
        let mut cmd = planner_chat_command("paper-paired-mcp");
        cmd.env_remove("MARKETEDGE_PAPER_CHAT_PREVIEW")
            .env("MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST", "1");
        cmd
    };
    for (name, value) in [
        ("MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST", None),
        ("MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST", Some("0")),
        ("MARKETEDGE_PAPER_POSITION_ACTIONS", Some("update")),
        ("MARKETEDGE_PAPER_CHAT_PREVIEW", Some("1")),
        ("MARKETEDGE_PAPER_MARKET", None),
    ] {
        let mut cmd = make();
        if let Some(v) = value {
            cmd.env(name, v);
        } else {
            cmd.env_remove(name);
        }
        assert!(!cmd.output().unwrap().status.success(), "{name}");
    }
    let out = preview_command()
        .env("MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST", "1")
        .output()
        .unwrap();
    assert!(!out.status.success());
    let mut mcp = Client::spawn(&mut make());
    mcp.request(1,"initialize",json!({"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"paired-mcp-test","version":"1"}}));
    mcp.send(json!({"jsonrpc":"2.0","method":"notifications/initialized"}));
    let tools = mcp.request(2, "tools/list", json!({}));
    let visible = tools["result"]["tools"]
        .as_array()
        .unwrap()
        .iter()
        .map(|t| t["name"].as_str().unwrap())
        .collect::<Vec<_>>();
    assert_eq!(
        visible,
        [
            "paper_get_context",
            "paper_force_watchlist_preview",
            "paper_prepare_watchlist",
            "paper_approve_and_add"
        ]
    );
    for invalid in [
        json!({"mode":"scheduled"}),
        json!({}),
        json!({"mode":"prepare","expectedSession":"2032-03-01"}),
    ] {
        assert_eq!(
            mcp.call(3, "paper_prepare_watchlist", invalid)["error"]["code"],
            -32602
        );
    }
    let valid_id = "70000000-0000-0000-0000-000000000001";
    for invalid in [
        json!({"tickers":["X"]}),
        json!({"proposalId":"00000000-0000-0000-0000-000000000000","tickers":["X"]}),
        json!({"proposalId":valid_id,"tickers":[]}),
        json!({"proposalId":valid_id,"tickers":["X","X"]}),
        json!({"proposalId":valid_id,"tickers":["not real"]}),
        json!({"proposalId":valid_id,"tickers":["X"],"price":1}),
        json!({"proposalId":valid_id,"tickers":["X"],"stopEvidenceId":"override"}),
    ] {
        assert_eq!(
            mcp.call(4, "paper_approve_and_add", invalid)["error"]["code"],
            -32602
        );
    }
    mcp.close();
}

#[test]
fn chat_preview_stdio_requires_opt_in_and_explicit_force_argument() {
    const TOOL: &str = "paper_force_watchlist_preview";
    for (enabled, positions) in [(false, false), (true, false), (true, true)] {
        let mut cmd = preview_command();
        if !enabled {
            cmd.env("MARKETEDGE_PAPER_CHAT_PREVIEW", "0");
        }
        if positions {
            cmd.env("MARKETEDGE_PAPER_POSITION_ACTIONS", "list");
        }
        let mut mcp = Client::spawn(&mut cmd);
        mcp.request(
            1,
            "initialize",
            json!({"protocolVersion":"2025-11-25","capabilities":{},
            "clientInfo":{"name":"preview-stdio-test","version":"1"}}),
        );
        mcp.send(json!({"jsonrpc":"2.0","method":"notifications/initialized"}));
        let listed = mcp.request(2, "tools/list", json!({}));
        let tools = listed["result"]["tools"].as_array().unwrap();
        let names = tools
            .iter()
            .map(|t| t["name"].as_str().unwrap())
            .collect::<Vec<_>>();
        for forbidden in ["paper_prepare_watchlist", "paper_approve_and_add"] {
            assert!(!names.contains(&forbidden));
            assert_eq!(
                mcp.call(6, forbidden, json!({}))["error"]["message"],
                "unknown tool"
            );
        }
        assert!(names.contains(&"paper_get_context"));
        assert_eq!(names.contains(&"paper_position"), positions);
        assert_eq!(names.contains(&TOOL), enabled);
        if !enabled {
            assert_eq!(
                mcp.call(3, TOOL, json!({"mode":"force"}))["error"]["message"],
                "unknown tool"
            );
        } else {
            let tool = tools.iter().find(|t| t["name"] == TOOL).unwrap();
            assert_eq!(tool["annotations"]["readOnlyHint"], false);
            assert_eq!(tool["annotations"]["idempotentHint"], false);
            assert_eq!(
                tool["inputSchema"],
                json!({"type":"object","properties":{"mode":{"type":"string","const":"force"}},
                "required":["mode"],"additionalProperties":false})
            );
            assert!(
                tool["description"]
                    .as_str()
                    .unwrap()
                    .contains("explicit current request")
            );
            for args in [
                json!({}),
                json!({"mode":"manual"}),
                json!({"mode":"scheduled"}),
                json!({"mode":null}),
                json!({"mode":"force","expectedSession":"2032-01-30"}),
                json!({"mode":"force","confirm":true}),
                json!({"mode":"force","portfolioId":"different"}),
                json!({"mode":"force","url":"other"}),
                json!({"mode":"force","apiKey":"private-input"}),
                json!({"mode":"force","submit":true}),
                json!({"mode":"force","testMaxMicroUsd":200000}),
            ] {
                let r = mcp.call(3, TOOL, args);
                assert_eq!(r["error"]["code"], -32602);
                assert!(!r.to_string().contains("private-input"));
            }
        }
        mcp.close();
    }
}

#[test]
fn misconfigured_chat_preview_fails_at_startup_without_exposing_credentials() {
    for (name, value, reason) in [
        ("MARKETEDGE_PAPER_MARKET", None, "MARKETEDGE_PAPER_MARKET"),
        (
            "MARKETEDGE_PAPER_MARKET",
            Some("global"),
            "MARKETEDGE_PAPER_MARKET",
        ),
        (
            "MARKETEDGE_PAPER_CHAT_PREVIEW",
            Some("on"),
            "MARKETEDGE_PAPER_CHAT_PREVIEW",
        ),
        (
            "MARKETEDGE_FOUNDRY_MODEL",
            Some("unsupported"),
            "unsupported Foundry billing profile",
        ),
        (
            "MARKETEDGE_FOUNDRY_ENDPOINT",
            None,
            "MARKETEDGE_FOUNDRY_ENDPOINT",
        ),
        (
            "MARKETEDGE_FOUNDRY_ENDPOINT",
            Some("http://127.0.0.1:1"),
            "HTTPS",
        ),
        (
            "MARKETEDGE_FOUNDRY_API_KEY",
            None,
            "MARKETEDGE_FOUNDRY_API_KEY",
        ),
        (
            "MARKETEDGE_FOUNDRY_API_KEY",
            Some("invalid secret with whitespace"),
            "MARKETEDGE_FOUNDRY_API_KEY",
        ),
    ] {
        let mut cmd = preview_command();
        if let Some(v) = value {
            cmd.env(name, v);
        } else {
            cmd.env_remove(name);
        }
        let out = cmd.output().unwrap();
        assert!(!out.status.success());
        assert!(out.stdout.is_empty());
        let err = String::from_utf8_lossy(&out.stderr);
        assert!(err.contains(reason), "{name}: {err}");
        assert!(!err.contains("not-a-live-key") && !err.contains("invalid secret"));
    }
}

#[test]
fn offline_stdio_handoff() {
    let input = example("india-context.json");
    let cli = Command::new(BIN)
        .arg("prompt")
        .arg(&input)
        .output()
        .unwrap();
    assert!(cli.status.success());
    let cli_prompt = String::from_utf8(cli.stdout).unwrap();

    let snapshot = TestSnapshot::new("handoff");
    fs::copy(input, snapshot.path()).unwrap();
    let mut mcp = Client::start(&snapshot.path());
    let initialized = mcp.request(
        1,
        "initialize",
        json!({
            "protocolVersion": "2025-11-25",
            "capabilities": {},
            "clientInfo": {"name": "synthetic-stdio-test", "version": "1"}
        }),
    );
    assert_eq!(initialized["result"]["protocolVersion"], "2025-11-25");
    assert!(initialized["result"]["capabilities"]["tools"].is_object());
    assert!(initialized["result"]["capabilities"]["resources"].is_null());
    mcp.send(json!({"jsonrpc": "2.0", "method": "notifications/initialized"}));

    let listed = mcp.request(2, "tools/list", json!({}));
    let tools = listed["result"]["tools"].as_array().unwrap();
    assert_eq!(tools.len(), 2);
    for (tool, name) in tools
        .iter()
        .zip(["swing_get_prompt", "swing_validate_reply"])
    {
        assert_eq!(tool["name"], name);
        assert_eq!(tool["annotations"]["readOnlyHint"], true);
        assert_eq!(tool["annotations"]["openWorldHint"], false);
        assert_eq!(tool["inputSchema"]["additionalProperties"], false);
    }
    assert_eq!(tools[1]["inputSchema"]["required"], json!(["reply"]));

    // Neither tool may reread the file after the initial load.
    fs::write(snapshot.path(), "{}").unwrap();
    let fetched = mcp.call(3, "swing_get_prompt", json!({}));
    assert_eq!(fetched["result"]["isError"], false);
    assert_eq!(fetched["result"]["content"][0]["text"], cli_prompt);

    let reply = fs::read_to_string(example("india-selection.json")).unwrap();
    let valid = mcp.call(4, "swing_validate_reply", json!({"reply": reply}));
    assert_eq!(valid["result"]["isError"], false);
    assert_eq!(
        valid["result"]["structuredContent"],
        json!({
            "valid": true, "snapshotId": "synthetic-india-2026-11-26",
            "portfolioId": "example-india", "targetSession": "2026-11-27"
        })
    );

    for (i, (bad, expected_reason)) in [
        (
            reply.replace("synthetic-india-2026-11-26", "another-snapshot"),
            "does not match",
        ),
        (
            reply.replace("synthetic-low", "invented-evidence"),
            "unknown swing-low evidence",
        ),
        (format!("```json\n{reply}\n```"), "invalid selection JSON"),
    ]
    .into_iter()
    .enumerate()
    {
        let invalid = mcp.call(5 + i as u32, "swing_validate_reply", json!({"reply": bad}));
        assert_eq!(invalid["result"]["isError"], true);
        let result = &invalid["result"]["structuredContent"];
        assert_eq!(result["valid"], false);
        assert!(result["reason"].as_str().unwrap().contains(expected_reason));
    }

    let other_path = mcp.call(8, "swing_get_prompt", json!({"path": "other.json"}));
    assert_eq!(other_path["error"]["code"], -32602);
    let extra_arg = mcp.call(
        9,
        "swing_validate_reply",
        json!({"reply": reply, "price": 100}),
    );
    assert_eq!(extra_arg["error"]["code"], -32602);
    mcp.close();
}

#[test]
fn paper_entry_stdio_only_lists_the_argument_free_read_only_check() {
    let mut mcp = Client::spawn(
        Command::new(BIN)
            .arg("paper-entry-mcp")
            .env("MARKETEDGE_PAPER_API_BASE", "http://127.0.0.1:1")
            .env(
                "MARKETEDGE_PAPER_PORTFOLIO_ID",
                "00000000-0000-0000-0000-000000000001",
            )
            .env(
                "MARKETEDGE_PAPER_API_APP_ID",
                "00000000-0000-0000-0000-000000000002",
            )
            .env("MARKETEDGE_PAPER_EXEC_AUTH", "managed-identity")
            .env_remove("MARKETEDGE_PAPER_EXEC_CLIENT_ID")
            .env_remove("MARKETEDGE_PAPER_PLAN_AUTH")
            .env_remove("MARKETEDGE_CLAW_PYTHON")
            .env_remove("MARKETEDGE_CLAW_KITE_API_KEY")
            .env_remove("MARKETEDGE_CLAW_KITE_ACCESS_TOKEN")
            .env_remove("MARKETEDGE_CLAW_KITE_NSE_TOKENS"),
    );
    let initialized = mcp.request(
        1,
        "initialize",
        json!({
            "protocolVersion": "2025-11-25",
            "capabilities": {},
            "clientInfo": {"name": "synthetic-entry-stdio-test", "version": "1"}
        }),
    );
    assert!(initialized["result"]["capabilities"]["tools"].is_object());
    mcp.send(json!({"jsonrpc": "2.0", "method": "notifications/initialized"}));
    let listed = mcp.request(2, "tools/list", json!({}));
    let tools = listed["result"]["tools"].as_array().unwrap();
    assert_eq!(tools.len(), 1);
    let tool = &tools[0];
    assert_eq!(tool["name"], "paper_check_entries");
    assert_eq!(tool["annotations"]["readOnlyHint"], true);
    assert_eq!(tool["annotations"]["openWorldHint"], true);
    assert_eq!(
        tool["inputSchema"],
        json!({"type": "object", "additionalProperties": false})
    );
    // Rejected calls must not fetch state, acquire tokens, or reach a quote provider.
    let rejected = mcp.call(3, "paper_check_entries", json!({"ticker": "INJECTED"}));
    assert_eq!(rejected["error"]["code"], -32602);
    let plan = mcp.call(4, "paper_submit_plan", json!({}));
    assert_eq!(plan["error"]["code"], -32602);
    mcp.close();
}

#[test]
fn swing_action_stdio_opt_in_exposes_only_bound_modes() {
    let command = || {
        let mut cmd = positions_command("paper-swing-mcp");
        cmd.env("MARKETEDGE_PAPER_EXEC_AUTH", "managed-identity")
            .env(
                "MARKETEDGE_PAPER_EXEC_CLIENT_ID",
                "00000000-0000-0000-0000-000000000003",
            )
            .env_remove("MARKETEDGE_CLAW_PYTHON")
            .env_remove("MARKETEDGE_CLAW_KITE_API_KEY")
            .env_remove("MARKETEDGE_CLAW_KITE_ACCESS_TOKEN")
            .env_remove("MARKETEDGE_CLAW_KITE_NSE_TOKENS");
        cmd
    };
    assert!(
        !command()
            .env_remove("MARKETEDGE_PAPER_SWING_ACTIONS")
            .output()
            .unwrap()
            .status
            .success()
    );
    assert!(
        !command()
            .env("MARKETEDGE_PAPER_SWING_ACTIONS", "1")
            .env_remove("MARKETEDGE_PAPER_EXEC_CLIENT_ID")
            .output()
            .unwrap()
            .status
            .success()
    );
    let mut mcp = Client::spawn(command().env("MARKETEDGE_PAPER_SWING_ACTIONS", "1"));
    let init = mcp.request(1, "initialize", json!({
        "protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"fixture","version":"1"}
    }));
    assert!(init["result"]["capabilities"]["tools"].is_object());
    mcp.send(json!({"jsonrpc":"2.0","method":"notifications/initialized"}));
    let listed = mcp.request(2, "tools/list", json!({}));
    let tools = listed["result"]["tools"].as_array().unwrap();
    assert_eq!(tools.len(), 1);
    assert_eq!(tools[0]["name"], "paper_run_swing");
    assert_eq!(tools[0]["annotations"]["readOnlyHint"], false);
    assert_eq!(
        tools[0]["inputSchema"]["properties"]["mode"]["enum"],
        json!(["manual", "scheduled"])
    );
    let invalid = mcp.call(
        3,
        "paper_run_swing",
        json!({"mode":"manual","observations":[]}),
    );
    assert_eq!(invalid["error"]["code"], -32602);
    assert_eq!(
        mcp.call(4, "paper_position", json!({}))["error"]["code"],
        -32602
    );
    mcp.close();
}

#[test]
fn unready_snapshot_fails_before_serving() {
    let snapshot = TestSnapshot::new("unready");
    let mut input: Value =
        serde_json::from_slice(&fs::read(example("india-context.json")).unwrap()).unwrap();
    input["prerequisitesReady"] = json!(false);
    fs::write(snapshot.path(), input.to_string()).unwrap();
    let output = Command::new(BIN)
        .arg("mcp")
        .arg(snapshot.path())
        .output()
        .unwrap();
    assert!(!output.status.success());
    assert!(output.stdout.is_empty());
    assert!(String::from_utf8_lossy(&output.stderr).contains("prerequisites are incomplete"));
}
