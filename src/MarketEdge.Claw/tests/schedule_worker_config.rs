use std::process::Command;

const BIN: &str = env!("CARGO_BIN_EXE_marketedge-swing-shadow");
const ID: &str = "11111111-2222-4333-8444-555555555555";

#[test]
fn cli_rejects_mixed_and_unbound_worker_environments_before_http_setup() {
    for (lane, own, other) in [("planner", "PLAN", "EXEC"), ("executor", "EXEC", "PLAN")] {
        let run = |args: &[&str], extra: &[(String, &str)]| {
            let mut command = Command::new(BIN);
            command
                .env_clear()
                .args(["paper-schedule-worker", lane])
                .args(args)
                .env("MARKETEDGE_PAPER_MARKET", "india")
                // Sentinel: if the local guard is bypassed, configuration must still fail before any I/O.
                .env("MARKETEDGE_PAPER_API_BASE", "not-a-url")
                .env(format!("MARKETEDGE_PAPER_{own}_CLIENT_ID"), ID);
            command.envs(extra.iter().map(|(key, value)| (key, value)));
            let output = command.output().unwrap();
            assert!(!output.status.success());
            assert!(output.stdout.is_empty());
            String::from_utf8(output.stderr).unwrap()
        };
        for key in [
            format!("MARKETEDGE_PAPER_{other}_AUTH"),
            format!("MARKETEDGE_PAPER_{other}_CLIENT_ID"),
            format!("MARKETEDGE_PAPER_{other}_CLIENT_SECRET"),
            "MARKETEDGE_PAPER_POSITIONS_CLIENT_ID".into(),
        ] {
            assert!(run(&["--status"], &[(key, "unexpected")]).contains("dedicated credentials"));
        }
        assert!(
            run(
                &["--status"],
                &[(format!("MARKETEDGE_PAPER_{own}_CLIENT_ID"), "")]
            )
            .contains("dedicated credentials")
        );
        assert!(
            run(
                &["--status"],
                &[("MARKETEDGE_PAPER_MARKET".into(), "mixed")]
            )
            .contains("fixed paper market")
        );
        assert!(run(&["--once"], &[]).contains("MARKETEDGE_PAPER_SCHEDULE_WORKER=1"));
        assert!(run(&[], &[]).contains("MARKETEDGE_PAPER_SCHEDULE_WORKER=1"));
        assert!(run(&["--status"], &[]).contains("MARKETEDGE_PAPER_API_BASE"));
    }
}
