//! Read-only five-minute candles. Execution freshness and the dated session remain caller policy.

use std::{
    collections::{BTreeMap, BTreeSet},
    env, fmt,
    path::{Path, PathBuf},
    time::{Duration, SystemTime},
};

use chrono::{DateTime, NaiveTime, TimeDelta, Utc};
use chrono_tz::{America::New_York, Asia::Kolkata};
use reqwest::{Client, StatusCode, header::HeaderValue};
use rust_decimal::Decimal;
use serde::{Deserialize, Serialize};
use tokio::{sync::Mutex, time::Instant};

use crate::Market;

mod yahoo;

pub const MAX_CANDLES: usize = 60;
const LOOKBACK: TimeDelta = TimeDelta::days(7);
const INTERVAL: TimeDelta = TimeDelta::minutes(5);
const MAX_KITE_BODY: usize = 256 * 1024;
const MAX_RAW_CANDLES: usize = 2_016;
const MAX_END_TIMESTAMP: i64 = 4_102_444_800; // 2100-01-01 UTC, also enforced by the helper.
const KITE_INTERVAL: Duration = Duration::from_millis(350);
const YAHOO_INTERVAL: Duration = Duration::from_secs(1);
const DEFAULT_BACKOFF: Duration = Duration::from_secs(30);

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum PriceSource {
    Zerodha,
    Sahi,
    Yahoo,
}

impl PriceSource {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Zerodha => "zerodha",
            Self::Sahi => "sahi",
            Self::Yahoo => "yahoo",
        }
    }

    fn quality(self) -> FeedQuality {
        match self {
            Self::Zerodha | Self::Sahi => FeedQuality::LicensedHistorical,
            Self::Yahoo => FeedQuality::DelayUnknown,
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum FeedQuality {
    LicensedHistorical,
    DelayUnknown,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum PriceBasis {
    Unadjusted,
}

#[derive(Clone, Copy, Debug, Deserialize, Eq, PartialEq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum FeedFailure {
    InvalidRequest,
    NotConfigured,
    InstrumentNotMapped,
    CredentialsExpired,
    NotEntitled,
    RateLimited,
    Timeout,
    OutputLimit,
    InvalidResponse,
    Unavailable,
    NoCompletedCandle,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct FeedError {
    pub failure: FeedFailure,
    pub source: Option<PriceSource>,
    pub fallback_reason: Option<FeedFailure>,
}

impl fmt::Display for FeedError {
    fn fmt(&self, out: &mut fmt::Formatter<'_>) -> fmt::Result {
        if let Some(source) = self.source {
            write!(out, "{}: ", source.as_str())?;
        }
        write!(out, "{:?}", self.failure)?;
        if let Some(reason) = self.fallback_reason {
            write!(out, " (Zerodha: {reason:?})")?;
        }
        Ok(())
    }
}

impl std::error::Error for FeedError {}

#[derive(Clone, Debug, Eq, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Observation {
    /// End of the completed candle, never the download time.
    pub observed_at: DateTime<Utc>,
    pub price: Decimal,
    pub source: PriceSource,
    pub fetched_at: DateTime<Utc>,
    pub basis: PriceBasis,
    pub quality: FeedQuality,
    pub interval_seconds: u16,
    pub completed: bool,
    pub fallback_reason: Option<FeedFailure>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Candle {
    pub started_at: DateTime<Utc>,
    pub observed_at: DateTime<Utc>,
    pub open: Decimal,
    pub high: Decimal,
    pub low: Decimal,
    pub close: Decimal,
    pub volume: u64,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CandleBatch {
    pub source: PriceSource,
    pub fetched_at: DateTime<Utc>,
    pub basis: PriceBasis,
    pub quality: FeedQuality,
    pub interval_seconds: u16,
    pub completed: bool,
    pub fallback_reason: Option<FeedFailure>,
    /// Completed, ascending by candle-end time, 300 seconds per candle.
    pub candles: Vec<Candle>,
}

/// Reuse one instance per runner. It serializes requests per source, spaces successive requests,
/// and observes provider backoff without retrying within a call.
pub struct DataProviders {
    client: Client,
    kite: Result<Kite, FeedFailure>,
    yahoo: YahooProvider,
    kite_gate: Mutex<Instant>,
}

struct Kite {
    authorization: HeaderValue,
    tokens: BTreeMap<String, u32>,
}

impl DataProviders {
    /// Read trusted host configuration once. Absent/bad Kite config does not disable Yahoo,
    /// and vice versa; failures are reported with the attempted source.
    pub fn from_env() -> Result<Self, FeedError> {
        let client = Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .https_only(true)
            .connect_timeout(Duration::from_secs(3))
            .timeout(Duration::from_secs(8))
            .build()
            .map_err(|_| error(FeedFailure::Unavailable, None, None))?;
        let kite = Kite::new(
            env::var("MARKETEDGE_CLAW_KITE_API_KEY").ok(),
            env::var("MARKETEDGE_CLAW_KITE_ACCESS_TOKEN").ok(),
            env::var("MARKETEDGE_CLAW_KITE_NSE_TOKENS").ok(),
        );
        Ok(Self {
            client,
            kite,
            yahoo: YahooProvider::from_env(),
            kite_gate: Mutex::new(Instant::now()),
        })
    }

    pub async fn last_completed_5m(
        &self,
        market: Market,
        ticker: &str,
        now: DateTime<Utc>,
    ) -> Result<Observation, FeedError> {
        self.last_completed_5m_since(market, ticker, now, DateTime::<Utc>::MIN_UTC)
            .await
    }

    /// If Kite has no completed candle ending at or after `not_before`, try Yahoo.
    pub async fn last_completed_5m_since(
        &self,
        market: Market,
        ticker: &str,
        now: DateTime<Utc>,
        not_before: DateTime<Utc>,
    ) -> Result<Observation, FeedError> {
        let batch = self
            .completed_5m_candles_since(market, ticker, now, 1, not_before)
            .await?;
        Ok(batch.last_observation())
    }

    pub async fn completed_5m_candles(
        &self,
        market: Market,
        ticker: &str,
        now: DateTime<Utc>,
        limit: usize,
    ) -> Result<CandleBatch, FeedError> {
        self.completed_5m_candles_since(market, ticker, now, limit, DateTime::<Utc>::MIN_UTC)
            .await
    }

    pub async fn completed_5m_candles_since(
        &self,
        market: Market,
        ticker: &str,
        now: DateTime<Utc>,
        limit: usize,
        not_before: DateTime<Utc>,
    ) -> Result<CandleBatch, FeedError> {
        let request = CandleRequest::new(market, ticker, now, limit, not_before)
            .map_err(|failure| error(failure, None, None))?;
        route(market, async { self.kite_candles(&request).await }, async {
            self.yahoo.candles(&request).await
        })
        .await
    }

    async fn kite_candles(&self, request: &CandleRequest) -> Result<Vec<Candle>, FeedFailure> {
        let kite = self.kite.as_ref().map_err(|failure| *failure)?;
        let token = kite
            .tokens
            .get(&request.ticker)
            .ok_or(FeedFailure::InstrumentNotMapped)?;
        let mut next = self.kite_gate.lock().await;
        ready(*next, KITE_INTERVAL).await?;
        *next = Instant::now() + KITE_INTERVAL;
        let result = self.download_kite(kite, *token, request, &mut next).await;
        *next = (*next).max(Instant::now() + KITE_INTERVAL);
        result
    }

    async fn download_kite(
        &self,
        kite: &Kite,
        token: u32,
        request: &CandleRequest,
        next: &mut Instant,
    ) -> Result<Vec<Candle>, FeedFailure> {
        let local = |time: DateTime<Utc>| {
            time.with_timezone(&Kolkata)
                .format("%Y-%m-%d %H:%M:%S")
                .to_string()
        };
        let mut response = self
            .client
            .get(format!(
                "https://api.kite.trade/instruments/historical/{token}/5minute"
            ))
            .header("X-Kite-Version", "3")
            .header(reqwest::header::AUTHORIZATION, kite.authorization.clone())
            .query(&[
                ("from", local(request.from)),
                ("to", local(request.now)),
                ("continuous", "0".into()),
                ("oi", "0".into()),
            ])
            .send()
            .await
            .map_err(http_failure)?;

        let status = response.status();
        let retry = retry_after(response.headers(), SystemTime::now().into());
        if status == StatusCode::TOO_MANY_REQUESTS {
            *next = Instant::now() + retry.unwrap_or(DEFAULT_BACKOFF);
            return Err(FeedFailure::RateLimited);
        }
        if let Some(retry) = retry.filter(|_| status == StatusCode::SERVICE_UNAVAILABLE) {
            *next = Instant::now() + retry;
        }
        if !matches!(
            status,
            StatusCode::OK | StatusCode::UNAUTHORIZED | StatusCode::FORBIDDEN
        ) {
            return Err(FeedFailure::Unavailable);
        }
        let bytes = read_http_body(&mut response).await?;
        parse_kite(status, &bytes, request)
    }
}

impl CandleBatch {
    fn last_observation(&self) -> Observation {
        let last = self.candles.last().expect("normalized nonempty batch");
        Observation {
            observed_at: last.observed_at,
            price: last.close,
            source: self.source,
            fetched_at: self.fetched_at,
            basis: self.basis,
            quality: self.quality,
            interval_seconds: self.interval_seconds,
            completed: self.completed,
            fallback_reason: self.fallback_reason,
        }
    }
}

/// Yahoo adapter for US prices and the connected India fallback. No broker credentials.
pub struct YahooProvider {
    python: Result<PathBuf, FeedFailure>,
    gate: Mutex<Instant>,
}

impl YahooProvider {
    pub fn from_env() -> Self {
        let python = env::var_os("MARKETEDGE_CLAW_PYTHON")
            .ok_or(FeedFailure::NotConfigured)
            .map(PathBuf::from)
            .and_then(|path| {
                valid_python_path(&path)
                    .then_some(path)
                    .ok_or(FeedFailure::InvalidRequest)
            });
        Self {
            python,
            gate: Mutex::new(Instant::now()),
        }
    }

    pub async fn last_completed_5m_since(
        &self,
        market: Market,
        ticker: &str,
        now: DateTime<Utc>,
        not_before: DateTime<Utc>,
    ) -> Result<Observation, FeedError> {
        let failure = |f| error(f, Some(PriceSource::Yahoo), None);
        let request = CandleRequest::new(market, ticker, now, 1, not_before).map_err(failure)?;
        let candles = self.candles(&request).await.map_err(failure)?;
        Ok(batch(PriceSource::Yahoo, None, candles).last_observation())
    }

    async fn candles(&self, request: &CandleRequest) -> Result<Vec<Candle>, FeedFailure> {
        let python = self.python.as_deref().map_err(|failure| *failure)?;
        let mut next = self.gate.lock().await;
        ready(*next, YAHOO_INTERVAL).await?;
        *next = Instant::now() + YAHOO_INTERVAL;
        let result = yahoo::download(python, request).await;
        *next = Instant::now()
            + if result == Err(FeedFailure::RateLimited) {
                DEFAULT_BACKOFF
            } else {
                YAHOO_INTERVAL
            };
        result
    }
}

impl Kite {
    fn new(
        api_key: Option<String>,
        access_token: Option<String>,
        tokens: Option<String>,
    ) -> Result<Self, FeedFailure> {
        let (api_key, access_token, tokens) = match (api_key, access_token, tokens) {
            (Some(key), Some(access), Some(tokens)) => (key, access, tokens),
            _ => return Err(FeedFailure::NotConfigured),
        };
        let valid_secret = |value: &str| {
            (1..=256).contains(&value.len())
                && value
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.'))
        };
        if !valid_secret(&api_key) || !valid_secret(&access_token) || tokens.len() > 262_144 {
            return Err(FeedFailure::InvalidRequest);
        }
        let tokens: BTreeMap<String, u32> =
            serde_json::from_str(&tokens).map_err(|_| FeedFailure::InvalidRequest)?;
        let distinct: BTreeSet<u32> = tokens.values().copied().collect();
        if tokens.is_empty()
            || tokens.len() > 10_000
            || distinct.len() != tokens.len()
            || distinct.contains(&0)
            || tokens
                .keys()
                .any(|ticker| canonical_ticker(Market::India, ticker).as_ref() != Ok(ticker))
        {
            return Err(FeedFailure::InvalidRequest);
        }
        let mut authorization = HeaderValue::from_str(&format!("token {api_key}:{access_token}"))
            .map_err(|_| FeedFailure::InvalidRequest)?;
        authorization.set_sensitive(true);
        Ok(Self {
            authorization,
            tokens,
        })
    }
}

struct CandleRequest {
    market: Market,
    ticker: String,
    from: DateTime<Utc>,
    now: DateTime<Utc>,
    limit: usize,
    not_before: DateTime<Utc>,
}

impl CandleRequest {
    fn new(
        market: Market,
        ticker: &str,
        now: DateTime<Utc>,
        limit: usize,
        not_before: DateTime<Utc>,
    ) -> Result<Self, FeedFailure> {
        if !(1..=MAX_CANDLES).contains(&limit)
            || not_before > now
            || now.timestamp() > MAX_END_TIMESTAMP
        {
            return Err(FeedFailure::InvalidRequest);
        }
        let from = now
            .checked_sub_signed(LOOKBACK)
            .filter(|date| date.timestamp() >= 0)
            .ok_or(FeedFailure::InvalidRequest)?;
        Ok(Self {
            market,
            ticker: canonical_ticker(market, ticker)?,
            from,
            now,
            limit,
            not_before,
        })
    }
}

fn canonical_ticker(market: Market, ticker: &str) -> Result<String, FeedFailure> {
    if ticker.len() > 23 || !ticker.is_ascii() {
        return Err(FeedFailure::InvalidRequest);
    }
    let ticker = ticker.to_ascii_uppercase();
    let ticker = if market == Market::India {
        ticker.strip_suffix(".NS").unwrap_or(&ticker)
    } else {
        &ticker
    };
    if !(1..=20).contains(&ticker.len())
        || !ticker.as_bytes()[0].is_ascii_alphanumeric()
        || !ticker.as_bytes()[ticker.len() - 1].is_ascii_alphanumeric()
        || !ticker.bytes().all(|b| {
            b.is_ascii_alphanumeric()
                || b == b'-'
                || (market == Market::Us && b == b'.')
                || (market == Market::India && b == b'&')
        })
    {
        return Err(FeedFailure::InvalidRequest);
    }
    if market == Market::Us
        && let Some((root, class)) = ticker.split_once('.')
        && (class.len() != 1
            || !class.bytes().all(|b| b.is_ascii_alphabetic())
            || !root.bytes().all(|b| b.is_ascii_alphanumeric()))
    {
        return Err(FeedFailure::InvalidRequest);
    }
    Ok(ticker.to_owned())
}

fn valid_python_path(path: &Path) -> bool {
    path.is_absolute()
        && (!cfg!(windows)
            || path
                .extension()
                .is_some_and(|ext| ext.eq_ignore_ascii_case("exe")))
}

fn error(
    failure: FeedFailure,
    source: Option<PriceSource>,
    fallback_reason: Option<FeedFailure>,
) -> FeedError {
    FeedError {
        failure,
        source,
        fallback_reason,
    }
}

async fn route(
    market: Market,
    kite: impl Future<Output = Result<Vec<Candle>, FeedFailure>>,
    yahoo: impl Future<Output = Result<Vec<Candle>, FeedFailure>>,
) -> Result<CandleBatch, FeedError> {
    let fallback_reason = if market == Market::India {
        match kite.await {
            Ok(candles) => return Ok(batch(PriceSource::Zerodha, None, candles)),
            Err(reason) => Some(reason),
        }
    } else {
        None
    };
    match yahoo.await {
        Ok(candles) => Ok(batch(PriceSource::Yahoo, fallback_reason, candles)),
        Err(failure) => Err(error(failure, Some(PriceSource::Yahoo), fallback_reason)),
    }
}

fn batch(
    source: PriceSource,
    fallback_reason: Option<FeedFailure>,
    candles: Vec<Candle>,
) -> CandleBatch {
    CandleBatch {
        source,
        fetched_at: SystemTime::now().into(),
        basis: PriceBasis::Unadjusted,
        quality: source.quality(),
        interval_seconds: 300,
        completed: true,
        fallback_reason,
        candles,
    }
}

async fn ready(next: Instant, spacing: Duration) -> Result<(), FeedFailure> {
    if next.saturating_duration_since(Instant::now()) > spacing {
        return Err(FeedFailure::RateLimited);
    }
    tokio::time::sleep_until(next).await;
    Ok(())
}

fn retry_after(headers: &reqwest::header::HeaderMap, now: DateTime<Utc>) -> Option<Duration> {
    let raw = headers.get(reqwest::header::RETRY_AFTER)?.to_str().ok()?;
    let seconds = if let Ok(seconds) = raw.parse::<u64>() {
        seconds
    } else {
        let until = DateTime::parse_from_rfc2822(raw).ok()?.with_timezone(&Utc);
        (until - now).num_seconds().max(0) as u64
    };
    Some(Duration::from_secs(seconds.clamp(1, 86_400)))
}

fn http_failure(error: reqwest::Error) -> FeedFailure {
    if error.is_timeout() {
        FeedFailure::Timeout
    } else {
        FeedFailure::Unavailable
    }
}

async fn read_http_body(response: &mut reqwest::Response) -> Result<Vec<u8>, FeedFailure> {
    if response
        .content_length()
        .is_some_and(|length| length > MAX_KITE_BODY as u64)
    {
        return Err(FeedFailure::OutputLimit);
    }
    let mut bytes = Vec::new();
    while let Some(chunk) = response.chunk().await.map_err(http_failure)? {
        if bytes.len() + chunk.len() > MAX_KITE_BODY {
            return Err(FeedFailure::OutputLimit);
        }
        bytes.extend(chunk);
    }
    Ok(bytes)
}

#[derive(Deserialize)]
struct KiteResponse {
    status: String,
    error_type: Option<String>,
    data: Option<KiteData>,
}

#[derive(Deserialize)]
struct KiteData {
    candles: Vec<KiteRow>,
}

type KiteRow = (
    String,
    serde_json::Number,
    serde_json::Number,
    serde_json::Number,
    serde_json::Number,
    u64,
);

fn parse_kite(
    status: StatusCode,
    bytes: &[u8],
    request: &CandleRequest,
) -> Result<Vec<Candle>, FeedFailure> {
    if status == StatusCode::UNAUTHORIZED {
        return Err(FeedFailure::CredentialsExpired);
    }
    let envelope = serde_json::from_slice::<KiteResponse>(bytes);
    if status == StatusCode::FORBIDDEN {
        return Err(
            if matches!(&envelope, Ok(e) if e.error_type.as_deref() == Some("TokenException")) {
                FeedFailure::CredentialsExpired
            } else {
                FeedFailure::NotEntitled
            },
        );
    }
    let envelope = envelope.map_err(|_| FeedFailure::InvalidResponse)?;
    if envelope.status != "success" || envelope.error_type.is_some() {
        return Err(FeedFailure::InvalidResponse);
    }
    let rows = envelope.data.ok_or(FeedFailure::InvalidResponse)?.candles;
    if rows.len() > MAX_RAW_CANDLES {
        return Err(FeedFailure::OutputLimit);
    }
    normalize(
        request,
        rows.into_iter()
            .map(|(timestamp, open, high, low, close, volume)| {
                let start = DateTime::parse_from_str(&timestamp, "%Y-%m-%dT%H:%M:%S%z")
                    .map_err(|_| FeedFailure::InvalidResponse)?
                    .with_timezone(&Utc);
                candle(
                    start,
                    [&open, &high, &low, &close].map(ToString::to_string),
                    volume,
                )
            }),
    )
}

fn candle(
    started_at: DateTime<Utc>,
    prices: [impl AsRef<str>; 4],
    volume: u64,
) -> Result<Candle, FeedFailure> {
    let [open, high, low, close] = prices.map(|price| Decimal::from_str_exact(price.as_ref()));
    let (Ok(open), Ok(high), Ok(low), Ok(close)) = (open, high, low, close) else {
        return Err(FeedFailure::InvalidResponse);
    };
    let observed_at = started_at
        .checked_add_signed(INTERVAL)
        .ok_or(FeedFailure::InvalidResponse)?;
    if started_at.timestamp() % 300 != 0
        || started_at.timestamp_subsec_nanos() != 0
        || low <= Decimal::ZERO
        || low > open.min(close)
        || high < open.max(close)
    {
        return Err(FeedFailure::InvalidResponse);
    }
    Ok(Candle {
        started_at,
        observed_at,
        open,
        high,
        low,
        close,
        volume,
    })
}

fn normalize(
    request: &CandleRequest,
    rows: impl IntoIterator<Item = Result<Candle, FeedFailure>>,
) -> Result<Vec<Candle>, FeedFailure> {
    let mut by_start = BTreeMap::new();
    for row in rows {
        let row = row?;
        if row.started_at < request.from
            || row.observed_at > request.now
            || row.observed_at < request.not_before
            || !regular_hours(request.market, &row)
        {
            continue;
        }
        let start = row.started_at;
        if by_start.insert(start, row).is_some() {
            return Err(FeedFailure::InvalidResponse);
        }
    }
    if by_start.is_empty() {
        return Err(FeedFailure::NoCompletedCandle);
    }
    let mut latest: Vec<_> = by_start.into_values().rev().take(request.limit).collect();
    latest.reverse();
    Ok(latest)
}

fn regular_hours(market: Market, row: &Candle) -> bool {
    let (start, end, hours) = match market {
        Market::India => (
            row.started_at.with_timezone(&Kolkata).time(),
            row.observed_at.with_timezone(&Kolkata).time(),
            [(9, 15), (15, 30)],
        ),
        Market::Us => (
            row.started_at.with_timezone(&New_York).time(),
            row.observed_at.with_timezone(&New_York).time(),
            [(9, 30), (16, 0)],
        ),
    };
    let [open, close] = hours.map(|(h, m)| NaiveTime::from_hms_opt(h, m, 0).unwrap());
    start >= open && end <= close && end > start
}

#[cfg(test)]
mod tests;
