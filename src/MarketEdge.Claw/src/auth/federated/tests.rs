use super::*;
use crate::auth::mock;
use serde_json::{Value, json};
use std::collections::BTreeMap;

const MI: Uuid = Uuid::from_u128(1234);
const OID: Uuid = Uuid::from_u128(5678);

fn jwt(claims: &Value) -> String {
    format!(
        "header.{}.signature",
        URL_SAFE_NO_PAD.encode(claims.to_string())
    )
}

fn assertion_claims() -> Value {
    json!({"iss":format!("https://login.microsoftonline.com/{TENANT}/v2.0"),
        "aud":EXCHANGE_AUDIENCE, "tid":TENANT, "oid":OID, "sub":OID})
}

fn api_claims(app: App, role: &str) -> Value {
    json!({"aud":API_APP, "tid":TENANT, "oid":app.principal, "azp":app.client, "roles":[role]})
}

fn fixture(base: &Url, access: Access, app: App) -> ApiClient {
    let mut api = ApiClient::mock(base.clone(), Uuid::from_u128(42), access);
    api.purpose = Purpose::ScheduleStatus;
    api.credentials = Credentials::AcaFederated(Federation {
        app,
        mi_client: MI,
        mi_principal: OID,
        identity_endpoint: identity_endpoint(base.join("msi/token").unwrap().as_str()).unwrap(),
        identity_header: HeaderValue::from_static("fixture-identity-header"),
    });
    api
}

#[test]
fn target_lane_and_identity_pins_fail_closed() {
    let base = Url::parse(API_ORIGIN).unwrap();
    let resource = format!("api://{API_APP}");
    assert!(Federation::check_target(&base, &resource, TENANT, false).is_ok());
    for (url, aud, tid, secret) in [
        ("http://127.0.0.1", resource.as_str(), TENANT, false),
        (
            "https://market-edge-dr-api-01.azurewebsites.net:444",
            &resource,
            TENANT,
            false,
        ),
        (API_ORIGIN, "api://other", TENANT, false),
        (API_ORIGIN, &resource, MI, false),
        (API_ORIGIN, &resource, TENANT, true),
    ] {
        assert!(Federation::check_target(&Url::parse(url).unwrap(), aud, tid, secret).is_err());
    }
    for (access, own, other) in [
        (Access::Plan, PLANNER, EXECUTOR),
        (Access::Execute, EXECUTOR, PLANNER),
    ] {
        assert!(Federation::bound_app(access, own.client, MI, OID).is_ok());
        for (app, mi, obj) in [
            (Uuid::nil(), MI, OID),
            (other.client, MI, OID),
            (own.client, MI, Uuid::nil()),
            (own.client, Uuid::nil(), OID),
            (own.client, own.client, OID),
            (own.client, MI, own.principal),
            (own.client, MI, MI),
            (own.client, other.client, OID),
        ] {
            assert!(Federation::bound_app(access, app, mi, obj).is_err());
        }
    }
    for access in [Access::Observe, Access::Positions] {
        assert!(Federation::bound_app(access, EXECUTOR.client, MI, OID).is_err());
    }
}

#[test]
fn identity_header_destinations_are_canonical_numeric_sidecars_only() {
    for valid in [
        "http://127.0.0.1:42356/msi/token",
        "http://[::1]:12356/msi/token",
        "http://169.254.255.2:8081/msi/token",
    ] {
        assert!(identity_endpoint(valid).is_ok());
    }
    for invalid in [
        IMDS,
        "http://169.254.169.254:8081/msi/token",
        "http://169.254.1.1:8081/msi/token",
        "https://127.0.0.1:42356/msi/token",
        "http://127.0.0.1:42356/other",
        "http://localhost:42356/msi/token",
        "http://example.test:42356/msi/token",
        "http://credential@127.0.0.1:42356/msi/token",
        "http://127.0.0.1:42356/msi/token?a=1",
        "http://127.0.0.1:42356/msi/token#fragment",
        "http://127.1:42356/msi/token",
        "http://127.0.0.1:42356/a/../msi/token",
        "http://169.254.255.2:9999/msi/token",
    ] {
        assert!(identity_endpoint(invalid).is_err(), "{invalid}");
    }
}

#[tokio::test]
async fn both_lanes_select_the_mi_then_exchange_as_the_existing_app() {
    for (access, app, role) in [
        (Access::Plan, PLANNER, "Portfolio.Plan"),
        (Access::Execute, EXECUTOR, "Portfolio.Execute"),
    ] {
        let token = jwt(&assertion_claims()); // client claims are optional on the assertion
        let final_token = jwt(&api_claims(app, role));
        let sidecar = mock::server({
            let token = token.clone();
            move |_| {
                (
                    200,
                    String::new(),
                    json!({"token_type":"Bearer", "expires_on":"4102444800",
                "access_token":token, "resource":EXCHANGE_AUDIENCE, "client_id":MI})
                    .to_string(),
                )
            }
        })
        .await;
        let entra = mock::server({
            let final_token = final_token.clone();
            move |_| {
                (
                    200,
                    String::new(),
                    json!({"token_type":"Bearer", "access_token":final_token, "expires_in":3600})
                        .to_string(),
                )
            }
        })
        .await;
        let api = fixture(&sidecar.base, access, app);
        let mut post = api.token_request().await.unwrap().build().unwrap();
        let path = format!("/{TENANT}/oauth2/v2.0/token");
        assert_eq!(
            post.url().as_str(),
            format!("https://login.microsoftonline.com{path}")
        );
        // Only the test rewrites the built request, after checking the production URL.
        *post.url_mut() = entra.base.join(&path).unwrap();
        let response = api.http.execute(post).await.unwrap();
        assert_eq!(api.read_token(response).await.unwrap().bearer, final_token);

        let calls = sidecar.received.lock().unwrap();
        assert_eq!(calls.len(), 1);
        let url = calls[0]
            .line
            .strip_prefix("GET ")
            .unwrap()
            .strip_suffix(" HTTP/1.1")
            .unwrap();
        let url = sidecar.base.join(url).unwrap();
        assert_eq!(url.path(), "/msi/token");
        let query: BTreeMap<_, _> = url.query_pairs().into_owned().collect();
        assert_eq!(
            query,
            BTreeMap::from([
                ("api-version".into(), "2019-08-01".into()),
                ("client_id".into(), MI.to_string()),
                ("resource".into(), EXCHANGE_AUDIENCE.into())
            ])
        );
        assert!(
            calls[0]
                .headers
                .to_lowercase()
                .contains("x-identity-header: fixture-identity-header\r\n")
        );
        assert!(!calls[0].headers.to_lowercase().contains("authorization:"));
        assert!(calls[0].body.is_empty());

        let posts = entra.received.lock().unwrap();
        assert_eq!(posts.len(), 1);
        assert_eq!(posts[0].line, format!("POST {path} HTTP/1.1"));
        assert!(!posts[0].headers.to_lowercase().contains("identity-header"));
        assert!(
            posts[0]
                .headers
                .contains("application/x-www-form-urlencoded")
        );
        let mut form = entra.base.clone();
        form.set_query(Some(&posts[0].body));
        let fields: BTreeMap<_, _> = form.query_pairs().into_owned().collect();
        assert_eq!(
            fields,
            BTreeMap::from([
                ("grant_type".into(), "client_credentials".into()),
                ("client_assertion".into(), token),
                ("client_assertion_type".into(), ASSERTION_TYPE.into()),
                ("client_id".into(), app.client.to_string()),
                ("scope".into(), format!("api://{API_APP}/.default"))
            ])
        );
    }
}

#[tokio::test]
async fn rejects_mismatched_assertions_before_building_an_exchange() {
    for (key, wrong) in [
        ("iss", json!(format!("https://sts.windows.net/{TENANT}/"))),
        ("aud", json!(API_APP)),
        ("tid", json!(MI)),
        ("oid", json!(MI)),
        ("sub", json!(MI)),
        ("appid", json!(PLANNER.client)),
        ("azp", json!(PLANNER.client)),
        ("expires_on", json!("1")),
        ("client_id", json!(PLANNER.client)),
        ("resource", json!(API_APP)),
        ("token_type", json!("Basic")),
    ] {
        let mut claims = assertion_claims();
        claims["appid"] = json!(MI);
        claims["azp"] = json!(MI);
        let mut response = json!({"expires_on":4102444800u64,"token_type":"Bearer"});
        if matches!(key, "expires_on" | "client_id" | "resource" | "token_type") {
            response[key] = wrong;
        } else {
            claims[key] = wrong;
        }
        response["access_token"] = json!(jwt(&claims));
        let sidecar = mock::server(move |_| (200, String::new(), response.to_string())).await;
        let api = fixture(&sidecar.base, Access::Plan, PLANNER);
        assert!(api.token_request().await.is_err(), "{key}");
        assert_eq!(sidecar.received.lock().unwrap().len(), 1);
    }
    let redirect = mock::server(|_| (307, "Location: /wrong\r\n".into(), String::new())).await;
    let api = fixture(&redirect.base, Access::Plan, PLANNER);
    assert!(api.token_request().await.is_err());
    assert_eq!(redirect.received.lock().unwrap().len(), 1);
}

#[test]
fn final_api_token_cannot_swap_tenant_audience_principal_client_or_role() {
    let api = fixture(
        &Url::parse("http://127.0.0.1:8081").unwrap(),
        Access::Plan,
        PLANNER,
    );
    for (key, wrong) in [
        ("aud", json!(EXCHANGE_AUDIENCE)),
        ("tid", json!(OID)),
        ("oid", json!(OID)),
        ("oid", json!(EXECUTOR.principal)),
        ("azp", json!(EXECUTOR.client)),
        ("appid", json!(MI)),
        ("roles", json!(["Portfolio.Execute"])),
        ("roles", json!(["Portfolio.Plan", "Portfolio.Execute"])),
        ("roles", json!([])),
    ] {
        let mut claims = api_claims(PLANNER, "Portfolio.Plan");
        claims["appid"] = json!(PLANNER.client);
        claims[key] = wrong;
        assert!(api.check_schedule_identity(&jwt(&claims)).is_err(), "{key}");
    }
    let mut v1 = api_claims(PLANNER, "Portfolio.Plan");
    v1.as_object_mut().unwrap().remove("azp");
    v1["appid"] = json!(PLANNER.client);
    v1["aud"] = json!(format!("api://{API_APP}"));
    assert!(api.check_schedule_identity(&jwt(&v1)).is_ok());
}

#[tokio::test]
async fn unsupported_commands_and_bearer_uses_are_refused_before_any_io() {
    for (lane, other) in [("planner", "executor"), ("executor", "planner")] {
        let check = |args: &[&str]| {
            check_command(
                &args.iter().map(|s| s.to_string()).collect::<Vec<_>>(),
                Some(lane),
            )
        };
        assert!(check(&["paper-schedule-worker", lane, "--status"]).is_ok());
        for args in [
            &["paper-plan-budgeted"][..],
            &["paper-mcp"],
            &["paper-paired-mcp"],
            &["paper-monitor"],
            &["paper-entry-mcp"],
            &["paper-shadow-monitor"],
            &["paper-telegram-settings-mcp"],
            &["paper-swing-mcp"],
            &["paper-positions-mcp"],
            &["paper-schedule-worker", lane],
            &["paper-schedule-worker", lane, "--once"],
            &["paper-schedule-worker", other, "--status"],
            &["paper-schedule-worker", lane, "--status", "--once"],
        ] {
            assert!(check(args).is_err());
        }
    }
    let server = mock::server(|_| panic!("unexpected network request")).await;
    let mut api = fixture(&server.base, Access::Plan, PLANNER);
    for cached in [false, true] {
        if cached {
            *api.token.lock().await = Some(CachedToken {
                bearer: "fixture".into(),
                refresh_after: Instant::now() + HTTP_TIMEOUT,
            });
        }
        for purpose in [Purpose::General, Purpose::ScheduleDispatch] {
            api.purpose = purpose;
            assert!(matches!(
                api.bearer(reqwest::Method::GET, "calendar").await,
                Err(ApiError::Configuration(_))
            ));
        }
        api.purpose = Purpose::ScheduleStatus;
        for (method, action) in [
            (reqwest::Method::GET, "screen"),
            (reqwest::Method::GET, "state"),
            (reqwest::Method::POST, "schedule/planner/claim"),
            (reqwest::Method::POST, "schedule/planner/finish"),
            (reqwest::Method::POST, "calendar"),
        ] {
            assert!(matches!(
                api.bearer(method, action).await,
                Err(ApiError::Configuration(_))
            ));
        }
    }
    assert!(server.received.lock().unwrap().is_empty());
}
