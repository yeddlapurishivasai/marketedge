use std::{path::Path, process::Stdio, time::Duration};

use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWriteExt},
    process::Command,
    time::timeout,
};

use super::{Candle, CandleRequest, FeedFailure, MAX_CANDLES, Market, candle, normalize};

const HELPER: &str = include_str!("../../python/yahoo_candles.py");
const TIMEOUT: Duration = Duration::from_secs(12);
const MAX_STDOUT: usize = 32 * 1024;
const MAX_STDERR: usize = 4 * 1024;

#[derive(Serialize)]
struct Request<'a> {
    version: u8,
    symbol: &'a str,
    market: Market,
    start: i64,
    end: i64,
    limit: usize,
}

#[derive(Deserialize)]
#[serde(untagged)]
enum Reply {
    Success(Success),
    Failure(Failure),
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Success {
    version: u8,
    symbol: String,
    rows: Vec<(i64, String, String, String, String, u64)>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Failure {
    version: u8,
    error: HelperFailure,
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum HelperFailure {
    InvalidRequest,
    NotConfigured,
    RateLimited,
    Timeout,
    Unavailable,
    InvalidResponse,
    NoCompletedCandle,
}

pub(super) async fn download(
    python: &Path,
    request: &CandleRequest,
) -> Result<Vec<Candle>, FeedFailure> {
    let symbol = match request.market {
        Market::India => format!("{}.NS", request.ticker),
        Market::Us => request.ticker.replace('.', "-"),
    };
    let input = serde_json::to_vec(&Request {
        version: 1,
        symbol: &symbol,
        market: request.market,
        start: request.from.timestamp(),
        end: request.now.timestamp(),
        limit: request.limit,
    })
    .map_err(|_| FeedFailure::InvalidRequest)?;
    let mut command = command(python);
    let output = run(&mut command, &input, TIMEOUT).await?;
    parse(&output, &symbol, request)
}

fn command(python: &Path) -> Command {
    let mut command = Command::new(python);
    command
        .args(["-I", "-B", "-c", HELPER])
        .env_clear()
        .current_dir(python.parent().unwrap_or(python));
    // Windows Python and system DLL lookups may require this non-secret OS variable.
    #[cfg(windows)]
    if let Some(root) = std::env::var_os("SystemRoot") {
        command.env("SystemRoot", root);
    }
    command
}

async fn run(
    command: &mut Command,
    input: &[u8],
    duration: Duration,
) -> Result<Vec<u8>, FeedFailure> {
    let mut child = command
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .kill_on_drop(true)
        .spawn()
        .map_err(|_| FeedFailure::NotConfigured)?;
    let mut stdin = child.stdin.take().ok_or(FeedFailure::Unavailable)?;
    let stdout = child.stdout.take().ok_or(FeedFailure::Unavailable)?;
    let stderr = child.stderr.take().ok_or(FeedFailure::Unavailable)?;
    let output = timeout(duration, async {
        let (_, stdout, stderr, status) = tokio::try_join!(
            async move {
                stdin
                    .write_all(input)
                    .await
                    .map_err(|_| FeedFailure::Unavailable)
            },
            read_limited(stdout, MAX_STDOUT),
            read_limited(stderr, MAX_STDERR),
            async { child.wait().await.map_err(|_| FeedFailure::Unavailable) },
        )?;
        if !status.success() || !stderr.is_empty() {
            return Err(FeedFailure::Unavailable);
        }
        Ok(stdout)
    })
    .await
    .unwrap_or(Err(FeedFailure::Timeout));
    if output.is_err() {
        let _ = child.start_kill();
        let _ = timeout(Duration::from_millis(250), child.wait()).await;
    }
    output
}

async fn read_limited(
    mut reader: impl AsyncRead + Unpin,
    limit: usize,
) -> Result<Vec<u8>, FeedFailure> {
    let mut bytes = vec![];
    let mut buffer = [0; 4096];
    loop {
        let count = reader
            .read(&mut buffer)
            .await
            .map_err(|_| FeedFailure::Unavailable)?;
        if count == 0 {
            return Ok(bytes);
        }
        if bytes.len() + count > limit {
            return Err(FeedFailure::OutputLimit);
        }
        bytes.extend_from_slice(&buffer[..count]);
    }
}

fn parse(
    output: &[u8],
    expected_symbol: &str,
    request: &CandleRequest,
) -> Result<Vec<Candle>, FeedFailure> {
    let reply: Reply = serde_json::from_slice(output).map_err(|_| FeedFailure::InvalidResponse)?;
    let success = match reply {
        Reply::Success(reply) if reply.version == 1 && reply.symbol == expected_symbol => reply,
        Reply::Failure(reply) if reply.version == 1 => {
            return Err(match reply.error {
                HelperFailure::InvalidRequest => FeedFailure::InvalidRequest,
                HelperFailure::NotConfigured => FeedFailure::NotConfigured,
                HelperFailure::RateLimited => FeedFailure::RateLimited,
                HelperFailure::Timeout => FeedFailure::Timeout,
                HelperFailure::Unavailable => FeedFailure::Unavailable,
                HelperFailure::InvalidResponse => FeedFailure::InvalidResponse,
                HelperFailure::NoCompletedCandle => FeedFailure::NoCompletedCandle,
            });
        }
        _ => return Err(FeedFailure::InvalidResponse),
    };
    if success.rows.len() > request.limit.min(MAX_CANDLES) {
        return Err(FeedFailure::OutputLimit);
    }
    normalize(
        request,
        success
            .rows
            .into_iter()
            .map(|(start, open, high, low, close, volume)| {
                candle(
                    DateTime::<Utc>::from_timestamp(start, 0)
                        .ok_or(FeedFailure::InvalidResponse)?,
                    [open, high, low, close],
                    volume,
                )
            }),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn subprocess_command_is_fixed_and_output_is_bounded() {
        let cmd = command(&std::env::current_exe().unwrap());
        let standard = cmd.as_std();
        let args: Vec<_> = standard.get_args().collect();
        assert_eq!(&args[..3], &["-I", "-B", "-c"]);
        assert_eq!(args[3], HELPER);
        #[cfg(not(windows))]
        assert_eq!(standard.get_envs().count(), 0);
        #[cfg(windows)]
        assert!(standard.get_envs().all(|(name, _)| name == "SystemRoot"));
        assert_eq!(
            read_limited(b"1234".as_slice(), 3).await,
            Err(FeedFailure::OutputLimit)
        );
        assert_eq!(read_limited(b"123".as_slice(), 3).await.unwrap(), b"123");
    }

    #[test]
    #[ignore = "fixture invoked as a subprocess by subprocess_deadline_and_pipes"]
    fn subprocess_fixture() {
        use std::io::Write;
        match std::env::var("MARKETEDGE_TEST_FEED_MODE").as_deref() {
            Ok("timeout") => std::thread::sleep(Duration::from_secs(30)),
            Ok("stdout") => std::io::stdout()
                .write_all(&[b'x'; MAX_STDOUT + 1])
                .unwrap(),
            Ok("stderr") => std::io::stderr()
                .write_all(&[b'x'; MAX_STDERR + 1])
                .unwrap(),
            _ => panic!("missing local fixture mode"),
        }
    }

    #[tokio::test]
    async fn subprocess_deadline_and_pipes() {
        for (mode, deadline, failure) in [
            ("timeout", Duration::from_millis(100), FeedFailure::Timeout),
            ("stdout", Duration::from_secs(5), FeedFailure::OutputLimit),
            ("stderr", Duration::from_secs(5), FeedFailure::OutputLimit),
        ] {
            let mut child = Command::new(std::env::current_exe().unwrap());
            child
                .args([
                    "--exact",
                    "providers::yahoo::tests::subprocess_fixture",
                    "--ignored",
                    "--nocapture",
                ])
                .env_clear()
                .env("MARKETEDGE_TEST_FEED_MODE", mode);
            #[cfg(windows)]
            if let Some(root) = std::env::var_os("SystemRoot") {
                child.env("SystemRoot", root);
            }
            assert_eq!(run(&mut child, &[], deadline).await, Err(failure), "{mode}");
        }
    }

    #[test]
    fn protocol_checks_version_identity_count_and_failure() {
        let now = DateTime::parse_from_rfc3339("2026-11-25T14:40:00Z")
            .unwrap()
            .with_timezone(&Utc);
        let request = CandleRequest::new(Market::Us, "BRK.B", now, 1, now).unwrap();
        let end = now.timestamp() - 300;
        let output = format!(
            r#"{{"version":1,"symbol":"BRK-B","rows":[[{end},"1","1.1","1","1.05",123]]}}"#
        );
        assert_eq!(
            parse(output.as_bytes(), "BRK-B", &request).unwrap()[0].observed_at,
            now
        );
        assert_eq!(
            parse(output.as_bytes(), "BRK-A", &request),
            Err(FeedFailure::InvalidResponse)
        );
        assert_eq!(
            parse(
                br#"{"version":1,"error":"rate_limited"}"#,
                "BRK-B",
                &request
            ),
            Err(FeedFailure::RateLimited)
        );
        assert_eq!(
            parse(
                br#"{"version":1,"rows":[],"error":"rate_limited"}"#,
                "BRK-B",
                &request
            ),
            Err(FeedFailure::InvalidResponse)
        );
    }
}
