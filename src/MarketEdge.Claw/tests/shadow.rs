use marketedge_swing_shadow::{Context, Decision, Selection, SlotInput, evaluate, prompt};
use rust_decimal::Decimal;
use serde_json::{Value, from_value, json};

fn candidate(ticker: &str, technical: Option<bool>, fundamental: Option<bool>) -> Value {
    json!({
        "ticker": ticker, "stage2": true, "technicalHit": technical, "fundamentalHit": fundamental,
        "technical": {"scannerHits": ["fixture"]}, "fundamental": null, "stockAi": null,
        "scannerPerformance": [{"closed": 2, "wins": 1}], "breakout": null, "nearBreakout": null,
        "movingAverages": {"sma10": "97", "sma20": "95", "sma50": "90", "sma200": "80", "ema20": "96"},
        "dailyCandles": [["2026-11-25","94","98","93","97",2000]],
        "confirmedSwingLows": {"low-1": "90"}
    })
}

fn fixture(market: &str) -> Value {
    let (open, close) = match market {
        "india" => ("2026-11-27T03:45:00Z", "2026-11-27T10:00:00Z"),
        "us" => ("2026-11-27T14:30:00Z", "2026-11-27T18:00:00Z"),
        _ => unreachable!(),
    };
    json!({
        "schemaVersion": "marketedge.swing-shadow.v1", "snapshotId": "fixture",
        "portfolioId": format!("swing-{market}"), "market": market, "asOfSession": "2026-11-25",
        "session": {"date": "2026-11-27", "open": open, "close": close},
        "cash": "10000", "planningEquity": "11000", "planningRegime": "risk_on",
        "costPerSharePerSide": "1", "prerequisitesReady": true,
        "skillPrompt": "Prefer a well-supported swing setup.", "maxSelected": 3,
        "maxPromptBytes": 20000, "closedPositionContext": {"trades": 3},
        "positions": [{"ticker": "HOLDING", "quantity": 10, "entry": "100", "initialStop": "90",
                       "currentStop": "90", "completedSma10": null}],
        "currentWatchlist": {"EXPIRED": {"id": "item-1", "lastAllowedSession": "2026-11-25"}},
        "candidates": [
            candidate("TECH", Some(true), None), candidate("FUND", None, Some(true)),
            candidate("BOTH", Some(true), Some(true)), candidate("NEITHER", Some(false), None),
            candidate("EXPIRED", Some(true), None), candidate("HOLDING", Some(true), None)
        ]
    })
}

fn pick(ticker: &str) -> Value {
    json!({"ticker": ticker, "confidence": 81, "reason": "Synthetic evidence.",
           "trigger": "100", "maxEntry": "105", "stopEvidenceId": "low-1", "maxQuantity": 1000})
}

fn selection(market: &str, tickers: &[&str]) -> Value {
    json!({"snapshotId": "fixture", "portfolioId": format!("swing-{market}"),
           "targetSession": "2026-11-27", "watchlist": tickers.iter().map(|ticker| pick(ticker)).collect::<Vec<_>>()})
}

fn slot(kind: &str, check_time: &str) -> Value {
    let quote = |price: &str| {
        json!({"source": "fixture", "observedAt": check_time,
        "price": price, "executionQuality": true})
    };
    json!({"slot": kind, "checkedAt": check_time, "regime": "caution",
           "regimeCurrentForSession": true, "maxObservationAgeSeconds": {"fixture": 300},
           "observations": {"HOLDING": quote("110"), "TECH": quote("100"), "FUND": quote("102")}})
}

fn report(
    context: Value,
    selection: Option<Value>,
    slot: Value,
) -> marketedge_swing_shadow::Report {
    let context = from_value::<Context>(context).unwrap();
    let selection = selection.map(|value| from_value::<Selection>(value).unwrap());
    let slot = from_value::<SlotInput>(slot).unwrap();
    evaluate(&context, selection.as_ref(), &slot).unwrap()
}

#[test]
fn both_markets_use_their_exchange_slots_with_no_writes() {
    for (market, kind, timestamp) in [
        ("india", "morning", "2026-11-27T04:15:00Z"),
        ("india", "afternoon", "2026-11-27T09:30:00Z"),
        ("us", "morning", "2026-11-27T15:00:00Z"),
        ("us", "afternoon", "2026-11-27T17:30:00Z"),
    ] {
        let report = report(
            fixture(market),
            Some(selection(market, &["TECH", "FUND"])),
            slot(kind, timestamp),
        );
        assert_eq!(
            report.scheduled_at,
            timestamp.parse::<chrono::DateTime<chrono::Utc>>().unwrap()
        );
        assert!(report.dry_run);
        assert_eq!(report.trading_writes, 0);
        assert_eq!(report.plan_error, None);
        assert_eq!(
            report.decisions[0].outcome,
            Decision::WouldRaiseStop {
                stop: Decimal::from(100)
            }
        );
        assert_eq!(
            report.decisions[1].outcome,
            Decision::WouldEnter {
                quantity: 18,
                price: Decimal::from(100),
                stop: Decimal::from(90),
                planned_loss: Decimal::from(216)
            }
        );
        assert_eq!(
            report.decisions[2].outcome,
            Decision::Skip {
                reason: "no_at_risk_slot"
            }
        );
    }
}

#[test]
fn prompt_uses_stage2_and_scanner_or_and_keeps_candles_and_metadata() {
    let mut context = fixture("india");
    let mut non_stage = candidate("NOTSTAGE", Some(true), Some(true));
    non_stage["stage2"] = json!(false);
    context["candidates"]
        .as_array_mut()
        .unwrap()
        .push(non_stage);
    let text = prompt(&from_value(context.clone()).unwrap()).unwrap();
    assert_eq!(
        text.split_once("\nCONTEXT\n").unwrap().0,
        include_str!("../prompts/long-swing-selection.md").trim_end()
    );
    let (_, rows) = text
        .split_once("CANDIDATES (one JSON line per ticker)\n")
        .unwrap();
    let rows = rows
        .lines()
        .map(|line| serde_json::from_str::<Value>(line).unwrap())
        .collect::<Vec<_>>();
    assert_eq!(
        rows.iter()
            .map(|row| row["ticker"].as_str().unwrap())
            .collect::<Vec<_>>(),
        ["TECH", "FUND", "BOTH"]
    );
    assert_eq!(rows[0]["dailyCandles"][0][0], "2026-11-25");
    assert_eq!(rows[0]["dailyHistoryIncomplete"], true);
    assert_eq!(rows[0]["completedDailyBarCount"], 1);
    assert_eq!(rows[0]["movingAverages"]["sma200"], "80");
    context["maxPromptBytes"] = json!(1700);
    assert!(
        prompt(&from_value(context.clone()).unwrap())
            .unwrap_err()
            .contains("budget")
    );
    context["prerequisitesReady"] = json!(false);
    assert!(
        prompt(&from_value(context).unwrap())
            .unwrap_err()
            .contains("incomplete")
    );
}

#[test]
fn exits_keep_working_without_a_valid_model_plan_or_a_moving_average() {
    let at = "2026-11-27T04:15:00Z";
    let mut observed = slot("morning", at);
    observed["observations"]["HOLDING"]["price"] = json!("89");
    for invalid in [
        None,
        Some(selection("india", &["EXPIRED"])),
        Some(selection("us", &["TECH"])),
    ] {
        let report = report(fixture("india"), invalid, observed.clone());
        assert!(report.plan_error.is_some());
        assert_eq!(report.decisions.len(), 1);
        assert_eq!(
            report.decisions[0].outcome,
            Decision::WouldExit {
                quantity: 10,
                price: Decimal::from(89)
            }
        );
    }
}

#[test]
fn price_bands_regime_and_stale_price_block_entries() {
    let mut observed = slot("afternoon", "2026-11-27T17:30:00Z");
    observed["regime"] = json!("risk_on");
    observed["observations"]["TECH"]["price"] = json!("106");
    observed["observations"]["FUND"]["observedAt"] = json!("2026-11-27T17:14:00Z");
    let selected = selection("us", &["TECH", "FUND"]);
    let checked = report(fixture("us"), Some(selected.clone()), observed.clone());
    assert_eq!(
        checked.decisions[1].outcome,
        Decision::Skip {
            reason: "above_max_entry"
        }
    );
    assert_eq!(
        checked.decisions[2].outcome,
        Decision::Skip {
            reason: "stale_observation"
        }
    );
    observed["regime"] = json!("risk_off");
    let checked = report(fixture("us"), Some(selected.clone()), observed.clone());
    assert_eq!(
        checked.decisions[1].outcome,
        Decision::Skip {
            reason: "regime_blocks_entry"
        }
    );
    observed["regime"] = json!("risk_on");
    observed["regimeCurrentForSession"] = json!(false);
    let checked = report(fixture("us"), Some(selected), observed);
    assert_eq!(
        checked.decisions[1].outcome,
        Decision::Skip {
            reason: "regime_blocks_entry"
        }
    );
}

#[test]
fn old_or_future_slot_cannot_authorize_a_hypothetical_fill() {
    let context = from_value::<Context>(fixture("india")).unwrap();
    let selection = from_value::<Selection>(selection("india", &["TECH"])).unwrap();
    for at in ["2026-11-27T04:14:59Z", "2026-11-27T04:20:00Z"] {
        let input = from_value::<SlotInput>(slot("morning", at)).unwrap();
        assert!(
            evaluate(&context, Some(&selection), &input)
                .unwrap_err()
                .contains("slot window")
        );
    }
}

#[test]
fn malformed_candidate_data_does_not_disable_existing_stops() {
    let mut context = fixture("india");
    context["candidates"][0]["dailyCandles"][0][0] = json!("2026-11-27");
    let mut observed = slot("morning", "2026-11-27T04:15:00Z");
    observed["observations"]["HOLDING"]["price"] = json!("89");
    let result = report(context, Some(selection("india", &["TECH"])), observed);
    assert!(
        result
            .plan_error
            .unwrap()
            .contains("invalid or duplicate candidate")
    );
    assert_eq!(result.decisions.len(), 1);
    assert!(matches!(
        result.decisions[0].outcome,
        Decision::WouldExit { .. }
    ));
}

#[test]
fn prompt_preserves_all_sixty_chronological_bars() {
    let mut context = fixture("india");
    let last = chrono::NaiveDate::from_ymd_opt(2026, 11, 25).unwrap();
    let mut date = last;
    let mut bars = Vec::new();
    while bars.len() < 60 {
        use chrono::Datelike;
        if date.weekday().number_from_monday() <= 5 {
            bars.push(json!([date, "94", "98", "93", "97", 2000]));
        }
        date = date.pred_opt().unwrap();
    }
    bars.reverse();
    context["candidates"][0]["dailyCandles"] = json!(bars);
    let text = prompt(&from_value(context).unwrap()).unwrap();
    let (_, rows) = text
        .split_once("CANDIDATES (one JSON line per ticker)\n")
        .unwrap();
    let tech = serde_json::from_str::<Value>(rows.lines().next().unwrap()).unwrap();
    assert_eq!(tech["dailyCandles"], json!(bars));
    assert_eq!(tech["completedDailyBarCount"], 60);
    assert_eq!(tech["dailyHistoryIncomplete"], false);
}

#[test]
fn prompt_labels_an_intraday_candle_without_counting_it_as_completed() {
    let mut context = fixture("india");
    context["candidates"][0]["technical"]["isIntraday"] = json!(true);
    let text = prompt(&from_value(context).unwrap()).unwrap();
    let (_, rows) = text
        .split_once("CANDIDATES (one JSON line per ticker)\n")
        .unwrap();
    let candidate = serde_json::from_str::<Value>(rows.lines().next().unwrap()).unwrap();
    assert_eq!(candidate["dailyCandles"].as_array().unwrap().len(), 1);
    assert_eq!(candidate["latestDailyBarProvisional"], true);
    assert_eq!(candidate["completedDailyBarCount"], 0);
}

#[test]
fn a_missing_holding_mark_blocks_sizing_without_disabling_other_protection() {
    let mut observed = slot("morning", "2026-11-27T04:15:00Z");
    observed["observations"]
        .as_object_mut()
        .unwrap()
        .remove("HOLDING");
    let report = report(
        fixture("india"),
        Some(selection("india", &["TECH"])),
        observed,
    );
    assert_eq!(
        report.decisions[0].outcome,
        Decision::Skip {
            reason: "missing_observation"
        }
    );
    assert_eq!(
        report.decisions[1].outcome,
        Decision::Skip {
            reason: "no_at_risk_slot"
        }
    );
    let mut observed = slot("morning", "2026-11-27T04:15:00Z");
    observed["observations"]
        .as_object_mut()
        .unwrap()
        .remove("HOLDING");
    observed["regime"] = json!("risk_on");
    let report = crate::report(
        fixture("india"),
        Some(selection("india", &["TECH"])),
        observed,
    );
    assert_eq!(
        report.decisions[1].outcome,
        Decision::Skip {
            reason: "equity_marks_incomplete"
        }
    );
}
