use super::*;
use std::future::ready;

fn time(value: &str) -> DateTime<Utc> {
    DateTime::parse_from_rfc3339(value).unwrap().to_utc()
}

fn kite_request(limit: usize) -> CandleRequest {
    CandleRequest::new(
        Market::India,
        "RELIANCE.NS",
        time("2026-11-25T09:28:00+05:30"),
        limit,
        DateTime::<Utc>::MIN_UTC,
    )
    .unwrap()
}

fn kite_response(rows: &str) -> String {
    format!(r#"{{"status":"success","data":{{"candles":[{rows}]}}}}"#)
}

#[test]
fn kite_uses_completed_bar_end_and_preserves_decimal_precision() {
    let response = kite_response(
        r#"["2026-11-25T09:25:00+0530",110,112,109,111,200],
           ["2026-11-25T09:20:00+0530",100,110,98,105.0123456789012345,300],
           ["2026-11-25T09:15:00+0530",100,110,98,101,400],
           ["2026-11-25T09:10:00+0530",100,110,98,100,500]"#,
    );
    let rows = parse_kite(StatusCode::OK, response.as_bytes(), &kite_request(60)).unwrap();
    assert_eq!(rows.len(), 2);
    assert_eq!(rows[1].started_at, time("2026-11-25T03:50:00Z"));
    assert_eq!(rows[1].observed_at, time("2026-11-25T03:55:00Z"));
    assert_eq!(rows[1].close.to_string(), "105.0123456789012345");
    let latest = parse_kite(StatusCode::OK, response.as_bytes(), &kite_request(1)).unwrap();
    assert_eq!(latest, rows[1..]);

    let mut constrained = kite_request(1);
    constrained.not_before = time("2026-11-25T03:56:00Z");
    assert_eq!(
        parse_kite(StatusCode::OK, response.as_bytes(), &constrained),
        Err(FeedFailure::NoCompletedCandle)
    );
}

#[test]
fn kite_rejects_bad_rows_and_keeps_security_errors_distinct() {
    let invalid_rows = [
        r#"["2026-11-25T09:15:00+0530",100,110,98,120,400]"#,
        r#"["2026-11-25T09:15:05+0530",100,110,98,105,400]"#,
        r#"["2026-11-25T09:15:00+0530",100,110,98,105,400],
           ["2026-11-25T09:15:00+0530",100,110,98,105,400]"#,
    ];
    for rows in invalid_rows {
        assert_eq!(
            parse_kite(
                StatusCode::OK,
                kite_response(rows).as_bytes(),
                &kite_request(2)
            ),
            Err(FeedFailure::InvalidResponse)
        );
    }
    let request = kite_request(1);
    let auth_response = br#"{"status":"error","error_type":"TokenException","message":"secret"}"#;
    assert_eq!(
        parse_kite(StatusCode::FORBIDDEN, auth_response, &request),
        Err(FeedFailure::CredentialsExpired)
    );
    assert_eq!(
        parse_kite(
            StatusCode::FORBIDDEN,
            br#"{"status":"error","error_type":"PermissionException"}"#,
            &request
        ),
        Err(FeedFailure::NotEntitled)
    );
    assert_eq!(
        parse_kite(StatusCode::OK, kite_response("").as_bytes(), &request),
        Err(FeedFailure::NoCompletedCandle)
    );
}

#[tokio::test]
async fn india_uses_kite_first_and_records_fallback_while_us_skips_it() {
    let request = kite_request(1);
    let rows = || {
        let response = kite_response(r#"["2026-11-25T09:15:00+0530",100,110,98,105,400]"#);
        parse_kite(StatusCode::OK, response.as_bytes(), &request)
    };
    let primary = route(Market::India, ready(rows()), async {
        panic!("no fallback")
    })
    .await
    .unwrap();
    assert_eq!(primary.source, PriceSource::Zerodha);
    assert_eq!(primary.fallback_reason, None);
    let fallback = route(
        Market::India,
        ready(Err(FeedFailure::CredentialsExpired)),
        ready(rows()),
    )
    .await
    .unwrap();
    assert_eq!(fallback.source, PriceSource::Yahoo);
    assert_eq!(
        fallback.fallback_reason,
        Some(FeedFailure::CredentialsExpired)
    );
    assert_eq!(fallback.quality, FeedQuality::DelayUnknown);
    let us = route(
        Market::Us,
        async { panic!("US never uses Kite") },
        ready(rows()),
    )
    .await
    .unwrap();
    assert_eq!(us.source, PriceSource::Yahoo);
    assert_eq!(us.fallback_reason, None);
    let neither = route(
        Market::India,
        ready(Err(FeedFailure::RateLimited)),
        ready(Err(FeedFailure::Timeout)),
    )
    .await
    .unwrap_err();
    assert_eq!(neither.failure, FeedFailure::Timeout);
    assert_eq!(neither.fallback_reason, Some(FeedFailure::RateLimited));
}

#[tokio::test]
async fn uses_retry_after_without_waiting_through_a_provider_backoff() {
    let mut headers = reqwest::header::HeaderMap::new();
    headers.insert(reqwest::header::RETRY_AFTER, HeaderValue::from_static("30"));
    let at = time("2026-11-25T14:00:00Z");
    assert_eq!(retry_after(&headers, at), Some(Duration::from_secs(30)));
    headers.insert(
        reqwest::header::RETRY_AFTER,
        HeaderValue::from_static("Wed, 25 Nov 2026 14:01:00 GMT"),
    );
    assert_eq!(retry_after(&headers, at), Some(Duration::from_secs(60)));
    assert_eq!(
        super::ready(Instant::now() + DEFAULT_BACKOFF, KITE_INTERVAL).await,
        Err(FeedFailure::RateLimited)
    );
    assert_eq!(super::ready(Instant::now(), KITE_INTERVAL).await, Ok(()));
}

#[test]
fn rejects_symbol_injection_and_unbounded_requests() {
    for ticker in ["https://url", "^NSEI", "INFY.BO", "INFY --help", "../a"] {
        assert_eq!(
            canonical_ticker(Market::India, ticker),
            Err(FeedFailure::InvalidRequest)
        );
    }
    assert_eq!(canonical_ticker(Market::India, "m&m.ns").unwrap(), "M&M");
    assert_eq!(canonical_ticker(Market::Us, "brk.b").unwrap(), "BRK.B");
    assert!(canonical_ticker(Market::Us, "ABC.LSE").is_err());
    assert!(canonical_ticker(Market::Us, "ABC.NS").is_err());
    let now = time("2026-11-25T14:40:00Z");
    assert!(CandleRequest::new(Market::Us, "AAPL", now, 61, now).is_err());
    assert!(CandleRequest::new(Market::Us, "AAPL", now, 1, now + INTERVAL).is_err());
    assert!(!valid_python_path(Path::new("python")));
}
