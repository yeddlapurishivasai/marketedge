use super::*;
use crate::auth::mock::{self, Server};
use std::sync::{
    Arc,
    atomic::{AtomicBool, AtomicUsize, Ordering},
};

const ID: Uuid = Uuid::from_u128(42);
const DAY: &str = "2099-11-27";
const PREV: &str = "2099-11-26";
const SNAP: &str = "fixture-frozen-snapshot";
const PROPOSAL: Uuid = Uuid::from_u128(78);
const PRIVATE: &str = "never print or send this prior comparison again";

fn row(ticker: &str) -> Value {
    let mut row = json!({});
    for k in COLUMNS {
        row[k] = Value::Null;
    }
    row["ticker"] = json!(ticker);
    row["technicalHit"] = json!(true);
    row["quadrant"] = json!("leading");
    row["rs"] = json!(84.25);
    row
}
fn screen(market: Market, tickers: &[String]) -> Value {
    let (open, close) = match market {
        Market::India => ("03:45", "10:00"),
        Market::Us => ("14:30", "21:00"),
    };
    json!({"schemaVersion":"marketedge.swing-shadow.v1","market":market,"portfolioId":ID,
        "snapshotId":SNAP,"targetSession":DAY,"prerequisitesReady":true,"session":{"date":DAY,
        "open":format!("{DAY}T{open}:00Z"),"close":format!("{DAY}T{close}:00Z")},
        "portfolioBrief":{"preferences":"Prefer tight consolidations over extended breakouts.",
        "currency":if market==Market::India {"INR"} else {"USD"},"cash":12000,"openSwingPositions":1,"maxOpenSwingPositions":3},
        "eligibleCount":tickers.len(),"candidates":tickers.iter().map(|t|row(t)).collect::<Vec<_>>()})
}

#[tokio::test]
async fn readiness_measures_the_screen_without_claims_writes_or_inference() {
    let value = screen(Market::Us, &["A".into(), "B".into()]);
    let http = mock::server(move |req| {
        assert!(req.line.starts_with("GET ") && req.line.contains("/screen "));
        (200, String::new(), value.to_string())
    }).await;
    let api = ApiClient::mock(http.base.clone(), ID, Access::Plan);
    let report = watchlist_readiness(&api, Market::Us).await.unwrap();
    assert_eq!(report["candidateCount"], 2);
    assert_eq!(report["ready"], true);
    assert_eq!(report["modelCalls"], 0);
    assert_eq!(report["writes"], 0);
    assert_eq!(http.received.lock().unwrap().len(), 2);
}
fn context(market: Market, names: &[String], padding: usize) -> Value {
    let mut v: Value =
        serde_json::from_str(include_str!("../../examples/india-context.json")).unwrap();
    v["session"] = screen(market, &[])["session"].clone();
    v["market"] = json!(market);
    v["asOfSession"] = json!(PREV);
    v["snapshotId"] = json!(SNAP);
    v["portfolioId"] = json!(ID);
    v["maxPromptBytes"] = json!(500_000);
    v["maxSelected"] = json!(10);
    v.as_object_mut().unwrap().remove("currentWatchlist");
    let base = v["candidates"][0].clone();
    v["candidates"] = json!(
        names
            .iter()
            .map(|name| {
                let mut r = base.clone();
                r["ticker"] = json!(name);
                r["stockAi"] = json!(" example.".repeat(padding));
                r
            })
            .collect::<Vec<_>>()
    );
    v
}
fn selection(name: Option<&str>) -> Value {
    let mut s: Value =
        serde_json::from_str(include_str!("../../examples/india-selection.json")).unwrap();
    s["snapshotId"] = json!(SNAP);
    s["portfolioId"] = json!(ID);
    s["targetSession"] = json!(DAY);
    if let Some(t) = name {
        s["watchlist"][0]["ticker"] = json!(t);
    } else {
        s["watchlist"] = json!([]);
    }
    s
}
fn ranked(t: &str) -> Value {
    json!({"finalists":[{"ticker":t,"rank":1,"comparison":PRIVATE,"verify":"Confirm contraction into the pivot."}]})
}
fn envelope(reply: Value) -> Value {
    json!({"model":provider::MODEL,"status":"completed","usage":{"input_tokens":78,"output_tokens":43},
        "output":[{"type":"reasoning","summary":[]},{"type":"message","role":"assistant","status":"completed",
        "content":[{"type":"output_text","text":reply.to_string()}]}]})
}
fn receipt_json(created: bool, names: &[String]) -> Value {
    json!({"planId":Uuid::from_u128(32),"targetSession":DAY,"tickers":names,"count":names.len(),"created":created,"revision":3})
}
struct Fixture {
    api: Server,
    foundry: Server,
    count: Arc<AtomicUsize>,
}
impl Fixture {
    async fn new(
        market: Market,
        screen: Value,
        first: Value,
        second: Value,
        failure: &'static str,
    ) -> Self {
        let claimed = AtomicBool::new(false);
        let screens = AtomicUsize::new(0);
        let api=mock::server(move |req| {
            assert!(req.headers.to_ascii_lowercase().contains("authorization: bearer mock-token"));
            let path=req.line.split_ascii_whitespace().nth(1).unwrap()
                .split_once("/agent/").unwrap().1.split('?').next().unwrap();
            if path==failure { return (409,String::new(),PRIVATE.into()); }
            if path=="preview/screen" && failure=="unsupported" { return (404,String::new(),PRIVATE.into()); }
            let body:Value=serde_json::from_str(&req.body).unwrap_or(Value::Null);
            let v=match path {
                "watchlist/reconcile"=>json!({"targetSession":DAY,"revision":2,"expired":0,"invalidated":1}),
                "screen" if failure=="replay-after-initial-screen" && screens.fetch_add(1,Ordering::SeqCst)>0=>{
                    let mut replay=screen.clone();
                    replay.as_object_mut().unwrap().remove("candidates");
                    replay.as_object_mut().unwrap().remove("eligibleCount");
                    replay["acceptedPlan"]=receipt_json(false,&["WAITING".into()]);
                    replay
                },
                "screen" if screen["preview"] == true => {
                    let mut status=screen.clone();
                    let fields=status.as_object_mut().unwrap();
                    for k in ["preview","acceptedPlanId","eligibleCount","candidates","portfolioBrief"] {
                        fields.remove(k);
                    }
                    status["snapshotId"]=json!("A".repeat(64));
                    status["acceptedPlan"]=receipt_json(false,&[]);
                    status["acceptedPlan"]["planId"]=screen["acceptedPlanId"].clone();
                    status
                },
                "screen" | "preview/screen"=>screen.clone(),
                "screen/reserve" | "preview/reserve"=>{
                    assert_eq!(body,json!({"snapshotId":SNAP,"targetSession":DAY}));
                    if claimed.swap(true,Ordering::SeqCst) {return (409,String::new(),"reserved".into());}
                    let limit=match failure {
                        "bad-grant"=>HARD+1, "funded-grant"=>200_000, "higher-grant"=>200_001, _=>HARD,
                    };
                    json!({"portfolioId":ID,"targetSession":DAY,"snapshotId":SNAP,"maxMicroUsd":limit,"reserved":true})
                },
                "finalists" | "preview/finalists"=>{
                    assert_eq!(body["snapshotId"],SNAP);
                    let names:Vec<String>=decode(body["tickers"].clone()).unwrap();
                    let mut v=context(market,&names,if failure=="huge" {70_000} else {0});
                    if failure=="scope" {v["snapshotId"]=json!("wrong");}
                    if failure=="receipt-on-preview" {v = json!({"acceptedPlan":receipt_json(false,&[])});}
                    if failure=="receipt-on-finalists" {
                        v=screen.clone();
                        v.as_object_mut().unwrap().remove("candidates");
                        v.as_object_mut().unwrap().remove("eligibleCount");
                        v["acceptedPlan"]=receipt_json(false,&["WAITING".into()]);
                    }
                    if failure=="trailing-too-large" {v["candidates"][1]["stockAi"]=json!(" example.".repeat(80_000));}
                    v
                },
                "preview/save"=>{
                    assert!(claimed.load(Ordering::SeqCst));
                    assert_eq!(body["snapshotId"],SNAP);
                    let sel:Selection=decode(body["selection"].clone()).unwrap();
                    let reviewed=body["tickers"].as_array().unwrap();
                    assert!(sel.watchlist.iter().all(|p|reviewed.contains(&json!(p.ticker))));
                    let mut r=json!({"proposalId":PROPOSAL,"portfolioId":ID,"planId":screen["acceptedPlanId"],
                        "targetSession":DAY,"lastAllowedSession":DAY,"published":false,
                        "tickers":sel.watchlist.iter().map(|p|&p.ticker).collect::<Vec<_>>()});
                    if failure=="bad-save" {r["planId"]=json!(ID);}
                    r
                },
                p if p==format!("preview/{PROPOSAL}/add")=>{
                    if failure=="stale-add" {return (409,String::new(),PRIVATE.into());}
                    assert_eq!(body,json!({"tickers":["MANKIND"]}));
                    let mut r=json!({"receiptId":Uuid::from_u128(80),"proposalId":PROPOSAL,"portfolioId":ID,
                        "planId":Uuid::from_u128(77),"targetSession":DAY,"added":["MANKIND"],
                        "alreadyWaiting":["CUPID"],"resultingWatchlist":["CUPID","MANKIND"],"revision":4});
                    if failure=="out-of-scope-add" {r["added"]=json!(["UNLISTED"]);}
                    r
                },
                "finalists/submit"=>{
                    let names=body["selection"]["watchlist"].as_array().unwrap().iter()
                        .map(|p| p["ticker"].as_str().unwrap().to_string()).collect::<Vec<_>>();
                    assert!(names.iter().all(|n|body["tickers"].as_array().unwrap().contains(&json!(n))));
                    if failure=="replay-on-submit" {receipt_json(false,&["WAITING".into()])}
                    else {receipt_json(true,&names)}
                },
                _=>panic!("unexpected route {}",req.line),
            };
            (200,String::new(),v.to_string())
        }).await;
        let count = Arc::new(AtomicUsize::new(0));
        let seen = count.clone();
        let foundry = mock::server(move |req| {
            let n = seen.fetch_add(1, Ordering::SeqCst);
            assert!(n < 2);
            if failure == "provider" {
                return (502, String::new(), PRIVATE.into());
            }
            assert!(
                req.headers
                    .to_ascii_lowercase()
                    .contains("api-key: fake-key")
            );
            assert!(!req.headers.contains("mock-token"));
            (
                200,
                String::new(),
                if n == 0 {
                    first.to_string()
                } else {
                    second.to_string()
                },
            )
        })
        .await;
        Self {
            api,
            foundry,
            count,
        }
    }

    async fn run(&self, m: Market) -> Result<Value> {
        self.prepare(m).await.map(|receipt| json!(receipt))
    }

    async fn prepare(&self, m: Market) -> Result<PlanReceipt> {
        let api = ApiClient::mock(self.api.base.clone(), ID, Access::Plan);
        orchestrate(
            &api,
            m,
            RunMode::Prepare(Some(PREV.parse().unwrap())),
            || Ok(Provider::mock(self.foundry.base.clone())),
        )
        .await
        .and_then(|report| match report {
            Outcome::Receipt(receipt) => Ok(receipt),
            Outcome::Preview(_) => Err(Error("unexpected preview")),
        })
    }

    fn calls(&self) -> usize {
        self.count.load(Ordering::SeqCst)
    }
    fn submits(&self) -> usize {
        self.api
            .received
            .lock()
            .unwrap()
            .iter()
            .filter(|r| r.line.contains("/agent/finalists/submit?"))
            .count()
    }
}

mod preview;

#[tokio::test]
async fn scheduled_api_returns_typed_replay_and_refuses_stale_session_without_manual_fallback() {
    let m = Market::India;
    for deny in ["", "watchlist/reconcile"] {
        let mut s = screen(m, &[]);
        s.as_object_mut().unwrap().remove("candidates");
        s.as_object_mut().unwrap().remove("eligibleCount");
        s["acceptedPlan"] = receipt_json(false, &["ACTIVE".into()]);
        let f = Fixture::new(m, s, Value::Null, Value::Null, deny).await;
        let api = ApiClient::mock(f.api.base.clone(), ID, Access::Plan);
        let result = publish_scheduled(&api, m, PREV.parse().unwrap()).await;
        if deny.is_empty() {
            let r = result.unwrap();
            assert_eq!(r.plan_id, Uuid::from_u128(32));
            assert_eq!(r.tickers, ["ACTIVE"]);
            assert!(!r.created);
            assert_eq!(json!(r.run_summary), json!({"screenedCount":0,"shortlistedTickers":[],"selectedTickers":[]}));
        } else {
            assert!(result.is_err_and(|e| !e.contains(PRIVATE)));
        }
        assert_eq!(f.calls(), 0);
        let rs = f.api.received.lock().unwrap();
        let routes = rs
            .iter()
            .skip(1)
            .map(|r| r.line.split("/agent/").nth(1).unwrap())
            .collect::<Vec<_>>();
        assert_eq!(routes.len(), if deny.is_empty() { 2 } else { 1 });
        assert!(
            routes
                .iter()
                .all(|route| route.ends_with(&format!("?scheduledSession={PREV} HTTP/1.1")))
        );
    }
}

#[tokio::test]
async fn scheduled_completion_keeps_full_ai_shortlist_and_only_validated_final_selection() {
    for market in [Market::India, Market::Us] {
        for chosen in [Some("A"), None] {
            let names = ["A".to_owned(), "B".to_owned(), "C".to_owned(), "D".to_owned()];
            let mut first = ranked("A");
            first["finalists"].as_array_mut().unwrap().push(json!({
                "rank":2,"ticker":"B","comparison":PRIVATE,"verify":"Check prior resistance."
            }));
            let mut screened = screen(market, &names);
            screened["availableCount"] = json!(9999);
            let f = Fixture::new(market, screened,
                envelope(first), envelope(selection(chosen)), "trailing-too-large").await;
            let r = f.prepare(market).await.unwrap();
            let selected: Vec<_> = chosen.into_iter().collect();
            assert_eq!(json!(r.run_summary), json!({
                "screenedCount":names.len(),"shortlistedTickers":["A","B"],"selectedTickers":selected
            }));
            assert_eq!(json!(r), receipt_json(true, &r.tickers));
            assert!(!json!(r.run_summary).to_string().contains(PRIVATE));
            assert_eq!((f.calls(), f.submits()), (2, 1));
            let requests = f.api.received.lock().unwrap();
            let submitted: Value = serde_json::from_str(&requests.iter()
                .find(|r| r.line.contains("/finalists/submit?")).unwrap().body).unwrap();
            assert_eq!(submitted["tickers"], json!(["A"]));
        }
    }
}

#[tokio::test]
async fn empty_publications_and_concurrent_replays_report_this_invocations_measured_counts() {
    let market = Market::India;
    for failure in ["", "receipt-on-finalists", "replay-on-submit"] {
        let names = if failure.is_empty() { vec![] } else { vec!["A".into(), "B".into(), "C".into(), "D".into()] };
        let mut first = ranked("A");
        first["finalists"].as_array_mut().unwrap().push(json!({
            "rank":2,"ticker":"B","comparison":PRIVATE,"verify":"Check prior resistance."
        }));
        let f = Fixture::new(market, screen(market, &names),
            envelope(first), envelope(selection(Some("A"))), failure).await;
        let r = f.prepare(market).await.unwrap();
        if failure.is_empty() {
            assert_eq!(json!(r.run_summary), json!({"screenedCount":0,"shortlistedTickers":[],"selectedTickers":[]}));
        } else {
            assert_eq!(json!(r.run_summary), json!({"screenedCount":4,"shortlistedTickers":["A","B"],"selectedTickers":[]}));
            assert_eq!(r.tickers, ["WAITING"]);
        }
        assert_eq!(r.created, failure.is_empty());
        assert_eq!(f.calls(), match failure {
            "" => 0,
            "receipt-on-finalists" => 1,
            _ => 2,
        });
    }
    let f = Fixture::new(market, screen(market, &["A".into()]),
        envelope(json!({"finalists":[]})), Value::Null, "").await;
    let r = f.prepare(market).await.unwrap();
    assert_eq!(json!(r.run_summary), json!({"screenedCount":1,"shortlistedTickers":[],"selectedTickers":[]}));
    assert_eq!((f.calls(), f.submits()), (1, 1));
}

#[test]
fn run_summary_is_internal_to_receipts_and_ignores_upstream_metadata() {
    let original = receipt_json(false, &["WAITING".into()]);
    let mut upstream = original.clone();
    upstream["runSummary"] = json!({"screenedCount":9999,"shortlistedTickers":["FORGED"],"selectedTickers":["FORGED"],"rationale":PRIVATE});
    let mut r = receipt(&upstream, DAY.parse().unwrap(), None).unwrap();
    assert!(r.run_summary.is_none());
    r.run_summary = Some(RunSummary::new(237, vec!["A".into(), "B".into()], vec!["A".into()]).unwrap());
    assert_eq!(json!(r), original);
    let decoded: PlanReceipt = decode(json!(r)).unwrap();
    assert!(decoded.run_summary.is_none());
}

#[tokio::test]
async fn both_markets_review_every_row_once_then_only_scoped_chart_without_conversation() {
    for m in [Market::India, Market::Us] {
        let names = (0..237).map(|i| format!("S{i:03}")).collect::<Vec<_>>();
        let winner = names.last().unwrap();
        let f = Fixture::new(
            m,
            screen(m, &names),
            envelope(ranked(winner)),
            envelope(selection(Some(winner))),
            "",
        )
        .await;
        assert_eq!(f.run(m).await.unwrap()["tickers"], json!([winner]));
        assert_eq!((f.calls(), f.submits()), (2, 1));
        let records = f.foundry.received.lock().unwrap();
        let bodies = records
            .iter()
            .map(|r| serde_json::from_str::<Value>(&r.body).unwrap())
            .collect::<Vec<_>>();
        for b in &bodies {
            assert_eq!(b["store"], false);
            assert_eq!(b["truncation"], "disabled");
            for k in ["tools", "previous_response_id", "conversation", "messages"] {
                assert!(b.get(k).is_none());
            }
        }
        let screen_data: Value =
            serde_json::from_str(bodies[0]["input"].as_str().unwrap()).unwrap();
        assert_eq!(
            screen_data["portfolioBrief"],
            screen(m, &names)["portfolioBrief"]
        );
        assert!(
            !bodies[0]["input"]
                .as_str()
                .unwrap()
                .contains("currentWatchlist")
        );
        assert!(
            screen_data["rows"]
                .as_array()
                .unwrap()
                .iter()
                .map(|r| r[0].as_str().unwrap())
                .eq(names.iter().map(String::as_str))
        );
        assert_eq!(bodies[0]["max_output_tokens"], FIRST_OUTPUT);
        assert_eq!(bodies[1]["max_output_tokens"], FINAL_OUTPUT);
        let input = bodies[1]["input"].as_str().unwrap();
        assert!(
            !input.contains(PRIVATE)
                && !input.contains("currentWatchlist")
                && !input.contains("S000")
        );
        let data: Value = serde_json::from_str(input).unwrap();
        assert_eq!(data["candidates"].as_array().unwrap().len(), 1);
        assert_eq!(data["candidates"][0]["ticker"], *winner);
        let api = f.api.received.lock().unwrap();
        let routes = api
            .iter()
            .skip(1)
            .map(|r| r.line.split("/agent/").nth(1).unwrap())
            .collect::<Vec<_>>();
        assert_eq!(routes.len(), 6);
        for (r, route) in routes.iter().zip([
            "watchlist/reconcile",
            "screen",
            "screen/reserve",
            "watchlist/reconcile",
            "finalists",
            "finalists/submit",
        ]) {
            assert_eq!(*r, format!("{route}?scheduledSession={PREV} HTTP/1.1"));
        }
    }
}

#[tokio::test]
async fn accepted_or_empty_are_free_and_screening_can_recommend_none() {
    let m = Market::India;
    for (mode, paid, writes) in [("accepted", 0, 0), ("empty", 0, 1), ("no-finalists", 1, 1)] {
        let name = ["A".into()];
        let mut s = screen(m, if mode == "empty" { &[] } else { &name });
        if mode == "accepted" {
            s.as_object_mut().unwrap().remove("candidates");
            s["acceptedPlan"] = receipt_json(false, &[]);
        }
        let f = Fixture::new(m, s, envelope(json!({"finalists":[]})), Value::Null, "").await;
        assert_eq!(f.run(m).await.unwrap()["count"], 0);
        assert_eq!((f.calls(), f.submits()), (paid, writes));
    }
}

#[tokio::test]
async fn concurrent_or_repeated_invocations_cannot_repeat_an_uncertain_charge() {
    let m = Market::India;
    let f = Fixture::new(
        m,
        screen(m, &["A".into()]),
        Value::Null,
        Value::Null,
        "provider",
    )
    .await;
    let (a, b) = tokio::join!(f.run(m), f.run(m));
    assert!(a.is_err() && b.is_err() && f.run(m).await.is_err());
    assert_eq!((f.calls(), f.submits()), (1, 0));
}

#[tokio::test]
async fn fails_closed_at_each_boundary_without_submit_or_paid_retry() {
    let m = Market::India;
    for (mode, calls) in [
        ("watchlist/reconcile", 0),
        ("screen/reserve", 0),
        ("bad-count", 0),
        ("oversized", 0),
        ("bad-rank", 1),
        ("extra-ticker", 1),
        ("missing-usage", 1),
        ("high-usage", 1),
        ("incomplete", 1),
        ("scope", 1),
        ("huge", 1),
        ("unlisted-pick", 2),
        ("tool-output", 2),
        ("bad-json", 2),
    ] {
        let mut s = screen(m, &["A".into()]);
        let mut a = envelope(ranked("A"));
        let mut b = envelope(selection(Some("A")));
        match mode {
            "bad-count" => s["eligibleCount"] = json!(3),
            "oversized" => s = screen(m, &(0..4100).map(|i| format!("S{i}")).collect::<Vec<_>>()),
            "bad-rank" => {
                let mut r = ranked("A");
                r["finalists"][0]["rank"] = json!(2);
                a = envelope(r);
            }
            "extra-ticker" => a = envelope(ranked("X")),
            "missing-usage" => {
                a.as_object_mut().unwrap().remove("usage");
            }
            "high-usage" => a["usage"]["output_tokens"] = json!(FIRST_OUTPUT + 1),
            "incomplete" => a["status"] = json!("incomplete"),
            "unlisted-pick" => b = envelope(selection(Some("X"))),
            "tool-output" => b["output"][0]["type"] = json!("function_call"),
            "bad-json" => b["output"][1]["content"][0]["text"] = json!(PRIVATE),
            _ => (),
        }
        let f = Fixture::new(m, s, a, b, mode).await;
        let e = f.run(m).await.unwrap_err();
        assert!(!e.to_string().contains(PRIVATE));
        assert_eq!((f.calls(), f.submits()), (calls, 0), "{mode}");
    }
}

#[test]
fn largest_complete_ranked_prefix_uses_headroom_before_cutting_any_rank() {
    let names = (0..10).map(|i| format!("F{i}")).collect::<Vec<_>>();
    let mut c = context(Market::India, &names, 900);
    c["currentWatchlist"] = json!({});
    let mut ctx: Context = decode(c.clone()).unwrap();
    let (base, n) = final_request(c.clone(), &ctx, 0, Budget::BASE).unwrap();
    assert_eq!(n, 10);
    let first = TARGET - base.ceiling() + 1;
    let (req, n) = final_request(c.clone(), &ctx, first, Budget::BASE).unwrap();
    assert_eq!((n, req.ceiling() + first), (10, TARGET + 1));
    let over = HARD - base.ceiling() + 1;
    let (req, n) = final_request(c.clone(), &ctx, over, Budget::BASE).unwrap();
    assert_eq!(n, 9);
    assert!(req.ceiling() + over <= HARD);
    ctx.candidates.truncate(1);
    for (budget, limit) in [(Budget::BASE, 150_000), (Budget::FUNDED_RETEST, 200_000)] {
        let single = final_request(c.clone(), &ctx, 0, budget)
            .unwrap()
            .0
            .ceiling();
        for (bound, ok) in [
            (TARGET, true),
            (TARGET + 1, true),
            (limit, true),
            (limit + 1, false),
        ] {
            assert_eq!(
                final_request(c.clone(), &ctx, bound - single, budget).is_ok(),
                ok
            );
        }
    }
}

#[test]
fn rank_contract_rejects_repeated_excess_missing_or_oversized_explanations() {
    let names = (0..11).map(|i| format!("F{i}")).collect::<BTreeSet<_>>();
    let mut picks = (0..11)
        .map(|i| json!({"ticker":format!("F{i}"),"rank":i+1,"comparison":"test","verify":"Check swing low."}))
        .collect::<Vec<_>>();
    let parse = |p: &[Value]| rank_reply(&json!({"finalists":p}).to_string(), &names);
    assert!(parse(&picks).is_err());
    picks.pop();
    assert!(parse(&picks).is_ok());
    picks[1]["ticker"] = json!("F0");
    assert!(parse(&picks).is_err());
    picks.pop();
    picks[0]["comparison"] = json!("🚀".repeat(121));
    assert!(parse(&picks[0..1]).is_err());
}

#[test]
fn concise_ticker_list_keeps_order_and_rejects_duplicate_or_unsupplied_symbols() {
    let names = BTreeSet::from(["A".to_owned(), "B".to_owned()]);
    assert_eq!(rank_reply(r#"{"finalists":["B","A"]}"#, &names).unwrap(), ["B", "A"]);
    assert!(rank_reply(r#"{"finalists":["A","A"]}"#, &names).is_err());
    assert!(rank_reply(r#"{"finalists":["OUTSIDE"]}"#, &names).is_err());
    assert_eq!(rank_reply(r#"{"finalists":[]}"#, &names).unwrap(), Vec::<String>::new());
    let too_many = (0..11).map(|i| format!("F{i}")).collect::<Vec<_>>();
    let universe = too_many.iter().cloned().collect();
    assert!(rank_reply(&json!({"finalists":too_many}).to_string(), &universe).is_err());
}

#[test]
fn legacy_contiguous_ranks_are_normalized_without_relaxing_rank_uniqueness() {
    let names = BTreeSet::from(["A".to_owned(), "B".to_owned()]);
    let a = json!({"rank":1,"ticker":"A","comparison":"Tighter base","verify":"Check pivot"});
    let b = json!({"rank":2,"ticker":"B","comparison":"Wider base","verify":"Check volume"});
    assert_eq!(rank_reply(&json!({"finalists":[b.clone(),a.clone()]}).to_string(), &names).unwrap(), ["A", "B"]);
    assert!(rank_reply(&json!({"finalists":[a.clone(),a]}).to_string(), &names).is_err());
}

#[tokio::test]
async fn schema_constrained_ticker_reply_reaches_the_validated_final_pass() {
    let market = Market::Us;
    let f = Fixture::new(market, screen(market, &["A".into(),"B".into()]),
        envelope(json!({"finalists":["B","A"]})), envelope(selection(Some("B"))), "").await;
    let result = f.run(market).await.unwrap();
    assert_eq!(result["tickers"], json!(["B"]));
    assert_eq!(f.calls(), 2);
}

#[test]
fn omitted_example_and_verification_are_scoped_and_concise() {
    let names = BTreeSet::from(["A".to_owned(), "B".to_owned()]);
    let mut reply = ranked("A");
    reply["strongestOmitted"] = json!({"ticker":"B","reason":"Wider range than A."});
    assert_eq!(rank_reply(&reply.to_string(), &names).unwrap(), ["A"]);
    for symbol in ["A", "OUTSIDE"] {
        reply["strongestOmitted"]["ticker"] = json!(symbol);
        assert!(rank_reply(&reply.to_string(), &names).is_err());
    }
    let mut no_verify = ranked("A");
    no_verify["finalists"][0]
        .as_object_mut()
        .unwrap()
        .remove("verify");
    assert!(rank_reply(&no_verify.to_string(), &names).is_err());
    for reason in [" ".to_owned(), "x".repeat(161)] {
        reply["strongestOmitted"] = json!({"ticker":"B","reason":reason});
        assert!(rank_reply(&reply.to_string(), &names).is_err());
    }
}

#[tokio::test]
async fn malformed_or_overbroad_brief_stops_before_a_paid_call() {
    for changes in [
        json!({"preferences":"🚀".repeat(2001)}),
        json!({"currency":"USD"}),
        json!({"currentWatchlist":["WAITING"]}),
        json!({"cash":-1}),
        json!({"openSwingPositions":-1}),
    ] {
        let market = Market::India;
        let mut s = screen(market, &["A".into()]);
        s["portfolioBrief"]
            .as_object_mut()
            .unwrap()
            .extend(changes.as_object().unwrap().clone());
        let f = Fixture::new(market, s, Value::Null, Value::Null, "").await;
        assert!(f.run(market).await.is_err());
        assert_eq!((f.calls(), f.submits()), (0, 0));
    }
}

#[test]
fn representative_237_summaries_and_ten_complete_sixty_bar_charts() {
    let m = Market::India;
    let names = (0..237).map(|i| format!("STK{i:04}")).collect::<Vec<_>>();
    let mut s = screen(m, &names);
    for (i, r) in s["candidates"]
        .as_array_mut()
        .unwrap()
        .iter_mut()
        .enumerate()
    {
        r["rsRank"] = json!(i + 1);
        r["adClassification"] = json!("accumulating");
        r["adRatio"] = json!(0.61);
        r["stage2Class"] = json!("continuing");
        r["weeksInStage2"] = json!(9);
        r["fundamentalHit"] = json!(false);
        r["completedBarSession"] = json!(PREV);
        r["ema10ExtensionPct"] = json!(2.54);
        r["pivotDistancePct"] = json!(0.75);
        r["stopDistancePct"] = json!(3.213);
        r["rangeContraction"] = json!(0.715);
        r["relVolume"] = json!(1.32);
    }
    let h = header(&s, ID, m, DAY.parse().unwrap()).unwrap();
    let (_, Some(first)) = screen_request(&s, &h, Budget::BASE).unwrap() else {
        panic!("missing screen")
    };
    let mut detail = context(m, &names[..10], 0);
    for r in detail["candidates"].as_array_mut().unwrap() {
        r["dailyCandles"] = json!(
            (0..60)
                .map(|i| {
                    let d =
                        NaiveDate::from_ymd_opt(2099, 8, 1).unwrap() + chrono::TimeDelta::days(i);
                    let price = 235.75 + (i as f64) / 8.;
                    json!([
                        d,
                        price,
                        price + 2.25,
                        price - 1.25,
                        price + 0.75,
                        112325 + i * 1359
                    ])
                })
                .collect::<Vec<_>>()
        );
        r["technical"]["scannerMatches"]=json!((0..12).map(|i| json!({"scanDate":PREV,"scannerId":i,
            "name":"relative_strength_leader","evidence":{"volumeRatio":1.423,"priceChangePct":2.13},
            "source":"completed daily stock scanner"})).collect::<Vec<_>>());
        r["scannerPerformance"] = json!(
            (0..12)
                .map(|i| json!({"scannerId":i,"sampleCount":47,"wins":24,
            "winRatePct":51.06,"averageReturnPct":1.357,"asOfSession":PREV}))
                .collect::<Vec<_>>()
        );
    }
    for heavier in [false, true] {
        if heavier {
            for r in detail["candidates"].as_array_mut().unwrap() {
                let hits = r["technical"]["scannerMatches"].as_array_mut().unwrap();
                hits.extend(hits.clone());
            }
        }
        let mut validation = detail.clone();
        validation["currentWatchlist"] = json!({});
        let ctx: Context = decode(validation).unwrap();
        let rows = &detail["candidates"];
        let n = tiktoken_rs::o200k_base_singleton()
            .encode_ordinary(&rows.to_string())
            .len();
        let (req, reviewed) =
            final_request(detail.clone(), &ctx, first.ceiling(), Budget::BASE).unwrap();
        let ceiling = req.ceiling() + first.ceiling();
        eprintln!(
            "synthetic benchmark: 237 summaries, {n} chart tokens for ten finalists; {reviewed} full charts chosen, max {ceiling} micro-USD"
        );
        if heavier {
            assert!((33_000..39_000).contains(&n) && reviewed == 10 && ceiling > TARGET);
        } else {
            assert!((25_000..30_000).contains(&n) && reviewed == 10);
        }
        assert!(ceiling <= HARD);
    }
}

#[tokio::test]
async fn execution_credentials_cannot_reconcile_reserve_review_or_publish() {
    let api = mock::server(|_| panic!("wrong credential class reached the network")).await;
    for access in [Access::Observe, Access::Execute, Access::Positions] {
        let client = ApiClient::mock(api.base.clone(), ID, access);
        assert!(client.reconcile_planning(None).await.is_err());
        assert!(client.screen(None).await.is_err());
        for route in ["screen/reserve", "finalists", "finalists/submit"] {
            assert!(client.planning_post(route, None, &json!({})).await.is_err());
        }
    }
    assert!(api.received.lock().unwrap().is_empty());
}
