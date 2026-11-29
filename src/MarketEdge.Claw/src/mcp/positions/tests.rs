use super::*;
use crate::auth::mock;

const PORTFOLIO: Uuid = Uuid::from_u128(42);
const POSITION: Uuid = Uuid::from_u128(7);
const OBSERVED: &str = "2026-11-27T14:15:00.1234567+05:30";

fn tool(http: &mock::Server, actions: &str) -> PositionTool {
    PositionTool {
        api: ApiClient::mock(http.base.clone(), PORTFOLIO, Access::Positions),
        market: Market::India,
        allowed: allowlist(actions).unwrap(),
    }
}

fn entry(kind: &str, direction: &str, multiplier: u32, request: u128) -> Value {
    json!({"action":"entry","requestId":Uuid::from_u128(request),"symbol":"Example weekly 105 C",
        "instrumentType":kind,"direction":direction,"quantity":3,"contractMultiplier":multiplier,
        "price":41.000123,"observedAt":OBSERVED,"source":"simulated"})
}

fn change(action: &str, price: i32) -> Value {
    json!({"action":action,"requestId":Uuid::from_u128(500),"positionId":POSITION,
        "price":price,"observedAt":OBSERVED,"source":"simulated"})
}

#[test]
fn all_actions_share_one_fixed_post_preserve_original_observation_and_replay() {
    crate::runtime().unwrap().block_on(async {
        let http = mock::server(|req| {
            assert_eq!(req.line, format!("POST /api/portfolios/{PORTFOLIO}/agent/position-actions HTTP/1.1"));
            assert!(req.headers.to_ascii_lowercase().contains("authorization: bearer mock-token"));
            let body: Value = serde_json::from_str(&req.body).unwrap();
            let receipt = match body["action"].as_str().unwrap() {
                "list" => json!({"portfolioId":PORTFOLIO,"currency":"INR","cash":-150,
                    "positions":[{"portfolioId":PORTFOLIO,"id":POSITION,"origin":"agent","ticker":"Example weekly 105 C"}]}),
                "entry" => json!({"portfolioId":PORTFOLIO,"positionId":POSITION,"requestId":body["requestId"],
                    "status":"open","cashDelta":-123.000369,"realizedPnl":null}),
                "update" => json!({"portfolioId":PORTFOLIO,"positionId":POSITION,"requestId":body["requestId"],
                    "status":"updated","price":body["price"],"observedAt":body["observedAt"]}),
                "close" => json!({"portfolioId":PORTFOLIO,"positionId":POSITION,"requestId":body["requestId"],
                    "status":"closed","cashDelta":-150,"realizedPnl":-250}),
                _ => panic!(),
            };
            (200,String::new(),receipt.to_string())
        }).await;
        let mut expected = Vec::new();
        let requests = [
            json!({"action":"list"}), entry("stock","long",1,100), entry("option","short",100,101),
            entry("future","long",50,102), change("update",350), change("update",0), change("close",350), change("close",0),
        ];
        let mut t = tool(&http,"list");
        for (index,mut args) in requests.into_iter().enumerate() {
            let action = args["action"].as_str().unwrap().to_string();
            if matches!(action.as_str(),"update"|"close") { args["requestId"] = json!(Uuid::from_u128(500 + index as u128)); }
            t.allowed = allowlist(&action).unwrap();
            let r = t.call(args.clone()).await.unwrap().structured_content.unwrap();
            assert_eq!(r["portfolioId"], json!(PORTFOLIO));
            if action=="list" { assert_eq!(r["cash"],-150); }
            else {
                assert_eq!(r["requestId"], args["requestId"]);
                if action=="update" { assert_eq!(r["price"],args["price"]); assert_eq!(r["observedAt"],OBSERVED); }
                if action=="close" { assert_eq!(r["cashDelta"],-150); assert_eq!(r["realizedPnl"],-250); }
                assert_eq!(t.call(args.clone()).await.unwrap().structured_content.unwrap(),r);
                expected.push(args.clone());
            }
            expected.push(args);
        }
        let calls = http.received.lock().unwrap();
        assert_eq!(calls[0].line,"POST /token HTTP/1.1");
        assert_eq!(calls.len(),1+expected.len(), "no read preflight or automatic retry");
        for (call, expected) in calls[1..].iter().zip(expected) {
            assert_eq!(serde_json::from_str::<Value>(&call.body).unwrap(),expected);
        }
    });
}

#[test]
fn irrelevant_arguments_bad_ids_and_disabled_actions_never_reach_network() {
    crate::runtime().unwrap().block_on(async {
        let http = mock::server(|_| panic!("must not send")).await;
        let mut t = tool(&http, "list,entry,update,close");
        for args in [
            json!({"action":"list"}),
            entry("stock", "long", 1, 123),
            change("close", 2),
            change("update", 2),
        ] {
            for key in [
                "url",
                "portfolioId",
                "market",
                "revision",
                "expectedRevision",
                "path",
                "endpoint",
            ] {
                let mut bad = args.clone();
                bad[key] = json!("override");
                assert!(t.call(bad).await.is_err(), "{key}");
            }
            let mut irrelevant = args.clone();
            let form = args["action"].as_str().unwrap();
            let key = match form {
                "list" => "requestId",
                "entry" => "positionId",
                _ => "direction",
            };
            irrelevant[key] = json!(POSITION);
            assert!(t.call(irrelevant).await.is_err(), "{form}");
            if form != "list" {
                for (key, bad) in [
                    ("requestId", json!(Uuid::nil())),
                    ("requestId", json!("../other")),
                    ("source", json!("broker")),
                    ("price", json!("3")),
                    ("price", json!(-1)),
                    ("price", json!(0.0000001)),
                    ("observedAt", json!("2026-11-27T10:00:00")),
                ] {
                    let mut fill = args.clone();
                    fill[key] = bad;
                    assert!(t.call(fill).await.is_err(), "{form} {key}");
                }
            }
        }
        for args in [
            entry("stock", "long", 100, 12),
            change("update", -1),
            {
                let mut e = entry("future", "short", 50, 12);
                e["price"] = json!(0);
                e
            },
            {
                let mut c = change("close", 2);
                c["positionId"] = json!("../close");
                c
            },
        ] {
            assert!(t.call(args).await.is_err());
        }
        t.allowed = allowlist("update").unwrap();
        assert!(t.call(json!({"action":"list"})).await.is_err());
        assert!(t.call(change("close", 41)).await.is_err());
        assert!(http.received.lock().unwrap().is_empty());
    });
}

#[test]
fn older_mark_is_not_retimed_and_conflict_is_not_reported_as_an_update() {
    crate::runtime().unwrap().block_on(async {
        let current = "2026-11-27T14:16:00+05:30";
        let http = mock::server(move |req| {
            let body: Value = serde_json::from_str(&req.body).unwrap();
            assert_eq!(body["action"], "update");
            let at = DateTime::parse_from_rfc3339(body["observedAt"].as_str().unwrap()).unwrap();
            if at < DateTime::parse_from_rfc3339(current).unwrap() {
                return (409,String::new(),"older than recorded mark".into());
            }
            (200,String::new(),json!({"portfolioId":PORTFOLIO,"positionId":POSITION,
                "requestId":body["requestId"],"price":body["price"],"observedAt":current,"status":"updated"}).to_string())
        }).await;
        let t=tool(&http,"update");
        let mut newer=change("update",41);
        newer["observedAt"]=json!(current);
        let updated=t.call(newer).await.unwrap();
        assert_eq!(updated.structured_content.unwrap()["status"],"updated");
        let mut older=change("update",40);
        older["requestId"]=json!(Uuid::from_u128(501));
        let stale=t.call(older).await.unwrap();
        assert_eq!(stale.is_error,Some(true));
        assert!(stale.structured_content.unwrap()["reason"].as_str().unwrap().contains("409"));
        let calls=http.received.lock().unwrap();
        assert_eq!(calls.len(),3);
        assert_eq!(serde_json::from_str::<Value>(&calls[2].body).unwrap()["observedAt"],OBSERVED);
    });
}

#[test]
fn denied_or_ambiguous_writes_do_not_retry_or_echo_upstream() {
    crate::runtime().unwrap().block_on(async {
        for status in [302, 400, 401, 403, 409, 500] {
            let http = mock::server(move |req| {
                let body: Value = serde_json::from_str(&req.body).unwrap();
                assert_eq!(body["action"], "update");
                assert_eq!(body["observedAt"], OBSERVED);
                (
                    status,
                    "Location: /wrong-route\r\n".into(),
                    "sensitive upstream detail".into(),
                )
            })
            .await;
            let r = tool(&http, "update")
                .call(change("update", 41))
                .await
                .unwrap();
            assert_eq!(r.is_error, Some(true));
            let reason = r.structured_content.unwrap()["reason"]
                .as_str()
                .unwrap()
                .to_owned();
            assert!(reason.contains(&status.to_string()));
            assert!(!reason.contains("sensitive"));
            assert_eq!(http.received.lock().unwrap().len(), 2);
        }
    });
}

#[test]
fn rejects_mismatched_list_binding_and_write_receipt() {
    crate::runtime().unwrap().block_on(async {
        for (action,reply) in [
            ("list",json!({"portfolioId":PORTFOLIO,"currency":"USD","positions":[]})),
            ("list",json!({"portfolioId":PORTFOLIO,"currency":"INR","positions":[{"portfolioId":POSITION,"id":POSITION}]})),
            ("update",json!({"portfolioId":PORTFOLIO,"positionId":POSITION,"requestId":Uuid::from_u128(500),"status":"updated"})),
            ("close",json!({"portfolioId":POSITION,"positionId":POSITION,"requestId":Uuid::from_u128(500),"status":"closed"})),
            ("close",json!({"portfolioId":PORTFOLIO,"positionId":PORTFOLIO,"requestId":Uuid::from_u128(500),"status":"closed"})),
            ("close",json!({"portfolioId":PORTFOLIO,"positionId":POSITION,"requestId":POSITION,"status":"closed"})),
        ] {
            let http=mock::server(move |_|(200,String::new(),reply.to_string())).await;
            let args=if action=="list"{json!({"action":"list"})}else{change(action,41)};
            assert_eq!(tool(&http,action).call(args).await.unwrap().is_error,Some(true));
        }
    });
}

#[test]
fn planning_monitor_and_position_credentials_are_not_interchangeable() {
    crate::runtime().unwrap().block_on(async {
        let http = mock::server(|_| panic!("wrong access must fail before network")).await;
        for access in [Access::Plan, Access::Observe, Access::Execute] {
            let other = ApiClient::mock(http.base.clone(), PORTFOLIO, access);
            assert!(
                other
                    .position_action(&json!({"action":"list"}))
                    .await
                    .is_err()
            );
        }
        let bound = ApiClient::mock(http.base.clone(), PORTFOLIO, Access::Positions);
        assert!(bound.context(None).await.is_err());
        assert!(bound.tick(&json!({})).await.is_err());
        assert!(bound.state::<Value>().await.is_err());
        assert!(http.received.lock().unwrap().is_empty());
    });
}
