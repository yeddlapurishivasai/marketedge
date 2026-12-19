use chrono::{DateTime, SecondsFormat, Utc};
use marketedge_swing_shadow::{providers::PriceSource, valid_ticker};
use rust_decimal::Decimal;

use super::{Access, ApiClient, ApiError, Deserialize, StatusCode, bounded_json};

const ACTION: &str = "kite-candle";
const MAX_BYTES: usize = 8 * 1024;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Candle {
    ticker: String,
    price: Box<serde_json::value::RawValue>,
    observed_at: DateTime<Utc>,
    source: String,
}

#[derive(Deserialize)]
struct Problem {
    title: String,
}

impl ApiClient {
    /// Fetch only the bound portfolio's exact completed candle. Never cache the owner's session
    /// or the candle: the API resolves both on each request.
    pub(crate) async fn kite_candle(
        &self,
        ticker: &str,
        window: DateTime<Utc>,
    ) -> Result<Option<(Decimal, PriceSource)>, ApiError> {
        if !matches!(self.access, Access::Execute | Access::Observe) {
            return Err(ApiError::Configuration("execution credential required"));
        }

        if !valid_ticker(ticker) {
            return Err(ApiError::Configuration("invalid candle ticker"));
        }
        let mut url = self.url(ACTION);
        url.query_pairs_mut()
            .append_pair("ticker", ticker)
            .append_pair(
                "windowEnd",
                &window.to_rfc3339_opts(SecondsFormat::AutoSi, true),
            );
        let response = self.get_response(ACTION, url).await?;
        match response.status() {
            StatusCode::OK => {
                let row: Candle = bounded_json(response, ACTION, MAX_BYTES).await?;
                let price =
                    Decimal::from_str_exact(row.price.get()).map_err(|_| ApiError::Body(ACTION))?;
                let source = match row.source.as_str() {
                    "zerodha" => PriceSource::Zerodha,
                    "sahi" => PriceSource::Sahi,
                    _ => return Err(ApiError::Body(ACTION)),
                };
                if row.ticker != ticker || row.observed_at != window || price <= Decimal::ZERO {
                    return Err(ApiError::Body(ACTION));
                }
                Ok(Some((price, source)))
            }
            StatusCode::NO_CONTENT => Ok(None),
            status @ (StatusCode::CONFLICT
            | StatusCode::FORBIDDEN
            | StatusCode::SERVICE_UNAVAILABLE) => {
                let expected: &[&'static str] = match status {
                    StatusCode::CONFLICT => &["relogin-required", "broker-session-changed"],
                    StatusCode::FORBIDDEN => &["quote-permission-denied"],
                    _ => &[
                        "provider-unavailable",
                        "broker-not-configured",
                        "broker-credential-unavailable",
                    ],
                };
                let code = bounded_json::<Problem>(response, ACTION, MAX_BYTES)
                    .await
                    .ok()
                    .and_then(|problem| {
                        expected.iter().copied().find(|code| *code == problem.title)
                    });
                Err(code.map_or(ApiError::Status(ACTION, status), ApiError::CandleProblem))
            }
            status => Err(ApiError::Status(ACTION, status)),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::auth::mock;
    use serde_json::{Value, json};
    use uuid::Uuid;

    fn window() -> DateTime<Utc> {
        "2026-11-27T04:15:00Z".parse().unwrap()
    }

    #[tokio::test]
    async fn only_execution_and_observation_can_get_the_bound_candle() {
        let id = Uuid::from_u128(42);
        let mock = mock::server(move |req| {
            let path = format!("/api/portfolios/{id}/agent/kite-candle");
            let query = "ticker=M%26M&windowEnd=2026-11-27T04%3A15%3A00Z";
            assert_eq!(req.line, format!("GET {path}?{query} HTTP/1.1"));
            assert!(req.headers.lines().any(|line| line.eq_ignore_ascii_case("authorization: Bearer mock-token")));
            assert!(!req.headers.to_lowercase().contains("x-kite-"));
            assert!(req.body.is_empty());
            let candle = r#"{"ticker":"M&M","price":123.01234567890123456789,"observedAt":"2026-11-27T04:15:00Z","source":"zerodha"}"#;
            (200, String::new(), candle.into())
        }).await;
        for access in [Access::Plan, Access::Positions] {
            let api = ApiClient::mock(mock.base.clone(), id, access);
            assert!(matches!(
                api.kite_candle("M&M", window()).await,
                Err(ApiError::Configuration(_))
            ));
        }
        assert!(mock.received.lock().unwrap().is_empty());
        for access in [Access::Execute, Access::Observe] {
            let api = ApiClient::mock(mock.base.clone(), id, access);
            assert!(
                api.kite_candle("https://other.invalid", window())
                    .await
                    .is_err()
            );
            assert_eq!(
                api.kite_candle("M&M", window())
                    .await
                    .unwrap()
                    .unwrap()
                    .0
                    .to_string(),
                "123.01234567890123456789"
            );
        }
        assert_eq!(mock.received.lock().unwrap().len(), 4);
    }

    #[tokio::test]
    async fn selected_sahi_account_keeps_its_source() {
        let mock = mock::server(move |_| {
            let row = json!({"ticker":"WATCH","price":12.34,"observedAt":window(),"source":"sahi"});
            (200, String::new(), row.to_string())
        })
        .await;
        let api = ApiClient::mock(mock.base.clone(), Uuid::from_u128(1), Access::Execute);
        assert_eq!(
            api.kite_candle("WATCH", window()).await.unwrap(),
            Some((Decimal::new(1234, 2), PriceSource::Sahi))
        );
    }

    #[tokio::test]
    async fn malformed_success_is_not_a_missing_quote_or_a_mark() {
        let good = json!({"ticker":"WATCH","price":1,"observedAt":window(),"source":"zerodha"});
        let mut invalid = Vec::new();
        for (key, value) in [
            ("price", json!(0)),
            ("price", json!(-1)),
            ("price", json!("1")),
            ("price", json!({"value": 1})),
            ("observedAt", json!("2026-11-27T04:10:00Z")),
            ("observedAt", Value::Null),
            ("ticker", json!("OTHER")),
            ("source", json!("yahoo")),
            ("extra", json!(0)),
        ] {
            let mut row = good.clone();
            row[key] = value;
            invalid.push(row.to_string());
        }
        let mut missing = good;
        missing.as_object_mut().unwrap().remove("source");
        invalid.push(missing.to_string());
        invalid.push("x".repeat(MAX_BYTES + 1));
        let count = invalid.len();
        let mock = mock::server(move |_| (200, String::new(), invalid.pop().unwrap())).await;
        let api = ApiClient::mock(mock.base.clone(), Uuid::from_u128(1), Access::Execute);
        for _ in 0..count {
            assert!(matches!(
                api.kite_candle("WATCH", window()).await,
                Err(ApiError::Body(ACTION))
            ));
        }
    }

    #[tokio::test]
    async fn statuses_are_exact_redacted_and_never_redirected() {
        let cases = [
            (204, "", None),
            (
                409,
                r#"{"title":"relogin-required","detail":"private-detail"}"#,
                Some("relogin-required"),
            ),
            (
                409,
                r#"{"title":"RELOGIN-REQUIRED","detail":"relogin-required"}"#,
                Some("HTTP 409"),
            ),
            (
                403,
                r#"{"title":"relogin-required","detail":"private-detail"}"#,
                Some("HTTP 403"),
            ),
            (503, "private-detail", Some("HTTP 503")),
            (
                403,
                r#"{"title":"quote-permission-denied","detail":"private-detail"}"#,
                Some("quote-permission-denied"),
            ),
            (
                503,
                r#"{"title":"provider-unavailable","detail":"private-detail"}"#,
                Some("provider-unavailable"),
            ),
            (302, "private-detail", Some("HTTP 302")),
            (201, "private-detail", Some("HTTP 201")),
        ];
        let mut responses = cases.into_iter();
        let mock = mock::server(move |req| {
            assert!(req.line.contains("/agent/kite-candle?"));
            let (status, body, _) = responses.next().unwrap();
            let header = if status == 302 {
                "Location: /unexpected\r\n"
            } else {
                ""
            };
            (status, header.into(), body.into())
        })
        .await;
        let api = ApiClient::mock(mock.base.clone(), Uuid::from_u128(1), Access::Observe);
        for (_, _, expected) in cases {
            let result = api.kite_candle("WATCH", window()).await;
            if let Some(expected) = expected {
                let error = result.unwrap_err().to_string();
                assert!(error.contains(expected), "{error}");
                assert!(!error.contains("private-detail"));
            } else {
                assert_eq!(result.unwrap(), None);
            }
        }
        assert_eq!(mock.received.lock().unwrap().len(), cases.len() + 1);
    }
}
