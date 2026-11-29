use chrono::{DateTime, Utc};
use marketedge_swing_shadow::{
    Market,
    providers::{
        FeedError, FeedFailure, FeedQuality, Observation, PriceBasis, PriceSource, YahooProvider,
    },
};

use crate::auth::{ApiClient, ApiError};

pub(crate) trait QuoteFeed {
    async fn latest(
        &self,
        api: &ApiClient,
        market: Market,
        ticker: &str,
        now: DateTime<Utc>,
        window: DateTime<Utc>,
    ) -> Result<Option<Observation>, ApiError>;
}

pub(crate) struct ConnectedFeed(YahooProvider);

impl ConnectedFeed {
    pub(crate) fn from_env() -> Self {
        Self(YahooProvider::from_env())
    }
}

impl QuoteFeed for ConnectedFeed {
    async fn latest(
        &self,
        api: &ApiClient,
        market: Market,
        ticker: &str,
        now: DateTime<Utc>,
        window: DateTime<Utc>,
    ) -> Result<Option<Observation>, ApiError> {
        route(
            api,
            market,
            ticker,
            window,
            self.0.last_completed_5m_since(market, ticker, now, window),
        )
        .await
    }
}

pub(super) async fn route(
    api: &ApiClient,
    market: Market,
    ticker: &str,
    window: DateTime<Utc>,
    yahoo: impl Future<Output = Result<Observation, FeedError>>,
) -> Result<Option<Observation>, ApiError> {
    let fallback = if market == Market::India {
        let reason = match api.kite_candle(ticker, window).await {
            Ok(Some(price)) => {
                return Ok(Some(Observation {
                    observed_at: window,
                    price,
                    source: PriceSource::Zerodha,
                    fetched_at: Utc::now(),
                    basis: PriceBasis::Unadjusted,
                    quality: FeedQuality::LicensedHistorical,
                    interval_seconds: 300,
                    completed: true,
                    fallback_reason: None,
                }));
            }
            Ok(None) => FeedFailure::NoCompletedCandle,
            Err(ApiError::CandleProblem("relogin-required")) => FeedFailure::CredentialsExpired,
            Err(ApiError::CandleProblem("quote-permission-denied")) => FeedFailure::NotEntitled,
            Err(ApiError::CandleProblem("broker-not-configured")) => FeedFailure::NotConfigured,
            Err(ApiError::CandleProblem(
                "provider-unavailable" | "broker-session-changed" | "broker-credential-unavailable",
            )) => FeedFailure::Unavailable,
            // A denied portfolio, wrong session/window, or broken API response is not a feed outage.
            Err(error) => return Err(error),
        };
        eprintln!("PAPER: trying Yahoo for {ticker} (Zerodha: {reason:?})");
        Some(reason)
    } else {
        None
    };

    match yahoo.await {
        Ok(mut row) => {
            row.fallback_reason = fallback;
            Ok(Some(row))
        }
        Err(error) => {
            eprintln!("PAPER quote unavailable for {ticker}: {error}");
            if fallback.is_some() && error.failure != FeedFailure::NoCompletedCandle {
                return Err(ApiError::CandleProblem("yahoo-fallback-unavailable"));
            }
            Ok(None)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::auth::{Access, mock};
    use marketedge_swing_shadow::providers::FeedFailure;
    use uuid::Uuid;

    #[tokio::test]
    async fn us_keeps_yahoo_marks_and_missing_quotes_without_accessing_the_api() {
        let server = mock::server(|_| panic!("US quotes must never call the candle API")).await;
        let api = ApiClient::mock(server.base.clone(), Uuid::from_u128(123), Access::Execute);
        let window = "2026-11-27T15:00:00Z".parse().unwrap();
        let row = Observation {
            observed_at: window,
            price: rust_decimal::Decimal::new(10345, 2),
            source: PriceSource::Yahoo,
            fetched_at: window,
            basis: PriceBasis::Unadjusted,
            quality: FeedQuality::DelayUnknown,
            interval_seconds: 300,
            completed: true,
            fallback_reason: None,
        };
        assert_eq!(
            route(&api, Market::Us, "BRK.B", window, async { Ok(row.clone()) })
                .await
                .unwrap(),
            Some(row)
        );
        let missing = FeedError {
            source: Some(PriceSource::Yahoo),
            failure: FeedFailure::NoCompletedCandle,
            fallback_reason: None,
        };
        assert_eq!(
            route(&api, Market::Us, "BRK.B", window, async { Err(missing) })
                .await
                .unwrap(),
            None
        );
        assert!(server.received.lock().unwrap().is_empty());
    }
}
